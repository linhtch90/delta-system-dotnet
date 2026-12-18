---
title: "Service Boundaries That Hold: CQRS, Data Ownership & Polyglot Persistence"
series: "series-1-architecture-of-real-time-fintech"
part: 1
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["architecture-boundaries"]
prerequisites: ["series-0/part-01"]
code_refs: ["docs/architecture/architecture-deep-dive.md", "libs/Delta.Outbox/TransactionalOutboxPublisher.cs", "services/Delta.QueryService/Services/AnalyticsQueryService.cs", "tests/Delta.Architecture.Tests/ArchitectureTests.cs"]
tests: ["tests/Delta.Architecture.Tests/Delta.Architecture.Tests.csproj", "tests/Delta.QueryService.Tests/QueryServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Architecture.Tests/Delta.Architecture.Tests.csproj -c Release"]
devto_tags: ["architecture", "dotnet", "microservices", "cqrs"]
---

# Service Boundaries That Hold: CQRS, Data Ownership & Polyglot Persistence

> Most failed microservice systems are not failed deployments—they are distributed monoliths
> with network calls between tightly coupled modules. This article explains how Delta System
> draws boundaries around transaction capabilities, assigns one owner per data set, and
> uses separate stores for separate access patterns.

## TL;DR

- Boundaries follow **business capabilities and latency paths**, not database tables.
- Each stateful capability owns its write model; nobody reaches into another service's data.
- The synchronous transaction path and the analytical read model are separate systems joined
  by events.
- Every store is chosen for an access pattern: PostgreSQL for ACID state, Redis for
  ephemeral coordination, Kafka for transport, ClickHouse for OLAP, ScyllaDB for time-series
  reads.
- Architecture tests enforce dependency direction and controller conventions in CI.

## The distributed monolith trap

A common path from monolith to services goes like this:

1. Split controllers into separate deployments.
2. Keep shared database tables.
3. Add synchronous calls for every read and write.
4. Deploy seven services that must all be available for any request to succeed.

The result has the operational cost of a distributed system without its benefits. Boundaries
leak through shared schemas, cross-service joins, and synchronous chains.

Delta System avoids that trap by defining what each service owns and how information crosses
a boundary.

![Delta System runtime topology](../../architecture/scaling-resilience-topology.svg)

*Source: `docs/architecture/scaling-resilience-topology.puml`.*

## Boundary map and data ownership

| Service | Write ownership | Reads needed | Integration |
| :--- | :--- | :--- | :--- |
| Edge Gateway | none | tenant rate-limit state | HTTP to services, Redis counters |
| Ingestion | idempotency records | risk decision, ledger commitment | Redis, HTTP |
| Risk Engine | none (derived signals) | tenant rule cache, velocity counters | Redis cache, local counters |
| Ledger | `account_balances`, `ledger_entries`, `outbox_events` | previous balance | PostgreSQL, outbox relay to Kafka |
| Stream Processor | analytical sinks | consumer offsets | Kafka, ClickHouse, ScyllaDB, Redis |
| Query Service | none | OLAP and time-series | ClickHouse, ScyllaDB, near cache |
| Batch Processor | staging, executions, partitions, settlements, dead letters | ledger entries for settlement | PostgreSQL schema, Quartz, Kafka DLQ |

Rules that follow from this map:

- Only the ledger service writes balance and ledger rows.
- Only the query service serves dashboard summaries.
- Batch settlement reads ledger rows through its own schema/context rather than calling a
  write endpoint for every row.
- A service never references another service's C# assembly; the only allowed cross-service
  path is a contract (HTTP JSON or Kafka payload).

The architecture test suite enforces the assembly direction rule. See
[`ArchitectureTests.cs`](../../../tests/Delta.Architecture.Tests/ArchitectureTests.cs).

## Why CQRS here

The write path and the analytics path have incompatible priorities:

- **Write path:** low latency, strict ACID invariants, per-account concurrency, small rows.
- **Analytics path:** large scans, aggregations, historical queries, tolerance for
  eventual consistency.

Running analytics on the ledger database creates lock contention, unpredictable query plans,
and read amplification against the same rows checkout depends on.

Delta separates the paths:

1. The ledger commits a transaction and stages an outbox row.
2. A relay publishes events to Kafka.
3. The stream processor writes derived data into analytical stores.
4. The query service serves dashboards from those stores and a near cache.

The write model remains authoritative. The read model is disposable and rebuildable from
events. That is CQRS in its practical form—not a requirement to duplicate every entity, but
a deliberate split between correctness and query shape.

The query implementation lives in
[`AnalyticsQueryService`](../../../services/Delta.QueryService/Services/AnalyticsQueryService.cs).
It caches summaries through a two-tier near cache and falls back to a deterministic
projection when the analytical store is unavailable.

## Why polyglot persistence is justified (and bounded)

Polyglot persistence is often a solution looking for a problem. Here each store maps to a
specific access pattern:

| Store | Fit | Not used for |
| :--- | :--- | :--- |
| PostgreSQL 17 | ACID transactions, unique constraints, optimistic concurrency, outbox claiming with `SKIP LOCKED` | Dashboard aggregates |
| Valkey / Redis 8 | Atomic idempotency locks, fixed-window rate limits, L2 cache, invalidation pub/sub | Source of truth for money |
| Apache Kafka | Durable at-least-once transport between ledger and stream processor | Request/response calls |
| ClickHouse | Columnar aggregations (`count`, `sum`, `quantile`) over event history | Row-level transactional updates |
| ScyllaDB | High-cardinality time-series reads partitioned by `(tenant_id, bucket_day)` | Cross-partition aggregates |
| Quartz store (PostgreSQL) | Clustered trigger ownership and job history for batch | Business query API |

The cost of each additional store is real: operations, backup, upgrade paths, and failure
modes. The boundary map keeps each store's responsibility narrow enough to reason about.

## How state crosses boundaries without distributed transactions

A financial platform cannot wrap every service call in two-phase commit. Delta composes
local primitives instead:

1. **Idempotency key** prevents duplicate execution on retries.
2. **Risk decision** gates the ledger call.
3. **One database transaction** commits balance, ledger entry, and outbox row together.
4. **Outbox relay** moves events to Kafka with at-least-once delivery.
5. **Idempotent consumers** tolerate duplicate deliveries.

The outbox publisher enforces the critical part of this contract in code:
[`TransactionalOutboxPublisher`](../../../libs/Delta.Outbox/TransactionalOutboxPublisher.cs)
throws if `dbContext.Database.CurrentTransaction` is null. That makes “stage an event
outside the business transaction” a runtime error rather than a code-review convention.

## Boundaries that could be crossed—and why they are not

Consider a tempting shortcut: let the query service connect directly to PostgreSQL and run
`SUM(amount)` over `ledger_entries`.

- It would couple dashboard availability to the OLTP primary.
- A large tenant scan could block or slow balance updates.
- Schema changes in the ledger would break read queries.
- Scaling the read side would mean scaling the write database.

The event-driven read model avoids all four. The cost is eventual consistency. For a
dashboard that is an acceptable, explicit trade-off; for a balance check it would not be.

Another shortcut: let ingestion call the ledger for every status check. Instead, ingestion
keeps a receipt cache for idempotent replay, and the ledger stays dedicated to commits.

## Failure modes and operational implications

| Failure | Effect | Boundary safeguard |
| :--- | :--- | :--- |
| Query service down | Dashboards fail; checkout unaffected | Separate service and stores |
| ClickHouse down | Query returns cached or projection fallback | `AnalyticsQueryService` degradation path |
| Kafka down | Outbox rows accumulate; ledger commits continue | Outbox relay retries later |
| Stream processor down | Analytics lags; no data loss from ledger | Durable Kafka retention and manual commits |
| Ledger primary slow | Checkout slows; analytics unaffected | CQRS isolation and bounded pool |
| Cross-service project reference added | Compile-time coupling | Architecture governance tests fail CI |

## Prove it

Run the architecture governance suite:

```bash
dotnet test tests/Delta.Architecture.Tests/Delta.Architecture.Tests.csproj -c Release
```

It checks, among other rules, that controllers derive from `ControllerBase`, services do not
reference each other's assemblies, shared libraries do not depend on services, and services
use constructor-only injection.

Run the query tests to see degradation when analytical clients are absent or failing:

```bash
dotnet test tests/Delta.QueryService.Tests/Delta.QueryService.Tests.csproj -c Release
```

For the full narrative, read
[`architecture-deep-dive.md`](../../architecture/architecture-deep-dive.md).

## Design-defense questions

1. Why is the outbox table owned by the ledger schema instead of a separate integration
   service?
2. What would break first if the query service queried PostgreSQL directly under a flash
   sale?
3. Where is eventual consistency acceptable in this platform, and where is it not?
4. Why does the stream processor write to both ClickHouse and ScyllaDB instead of one store?
5. Which boundary would you move if team ownership changed, and what contract changes would
   that require?
6. How do architecture tests make boundary drift visible before code review?

## Next reading

- [Series 0, Part 1 — From Monolith to Services: Tracing One $50 Payment End to End](../series-0-building-production-dotnet10-service/part-01-from-monolith-to-services.md)
- [Series 2, Part 1 — AsyncLocal, DelegatingHandlers & Correlation](../series-2-production-dotnet10-deep-dives/part-01-asynclocal-correlation-request-context.md)
- [ADRs](../../adr/0001-dotnet10-architecture-and-platform-mapping.md) · [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
