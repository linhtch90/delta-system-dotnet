---
title: "From Monolith to Services: Tracing One $50 Payment End to End"
series: "series-0-building-production-dotnet10-service"
part: 1
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["system-overview"]
prerequisites: []
code_refs: ["services/Delta.EdgeGateway/Controllers/EdgeGatewayController.cs", "services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs", "services/Delta.RiskEngine/Services/ParallelRiskEvaluationService.cs", "services/Delta.LedgerService/Services/LedgerCommandService.cs", "libs/Delta.Outbox/OutboxEventEntity.cs"]
tests: ["tests/Delta.IngestionService.Tests/IngestionServiceTests.cs", "tests/Delta.LedgerService.Tests/LedgerServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release"]
devto_tags: ["dotnet", "microservices", "architecture", "fintech"]
---

# From Monolith to Services: Tracing One $50 Payment End to End

> Before choosing frameworks or databases, you need a precise picture of what happens between
> “customer taps Pay” and “analytics dashboard updates.” This article traces one `$50`
> payment through Delta System and shows where each service boundary earns its place.

## TL;DR

- Split services by **business capability and latency path**, not by database tables.
- The synchronous fast path is tiny: edge gateway → ingestion → risk → ledger.
- Idempotency protects retries; risk runs before any balance mutation.
- The ledger commits the balance change and an outbox event in one database transaction.
- Analytics is asynchronous: outbox → Kafka → stream processor → ClickHouse / ScyllaDB →
  query service.

## The scenario

A customer pays `$50` to a merchant through a mobile app.

```http
POST /api/v1/transactions
X-Tenant-Id: tenant-acme
X-Correlation-Id: corr-7f3c
Idempotency-Key: 3b0f1c2a-...

{
  "accountId": "acct-alice",
  "counterpartyId": "merchant-acme",
  "amount": 50.00,
  "currency": "USD",
  "region": "US-EAST",
  "deviceFingerprint": "device-ok"
}
```

The app might retry this request because of a subway tunnel, a load balancer timeout, or a
user double-tap. The platform must charge Alice once, block fraudulent payments, keep the
general ledger correct, and keep analytics fresh without slowing checkout down.

![Delta System system architecture](../../architecture/system-architecture.svg)

*Rendered from `docs/architecture/system-architecture.puml`.*

## Step 1 — The edge decides whether the tenant may talk

The public entry point is a classic ASP.NET Core controller:
[`EdgeGatewayController`](../../../services/Delta.EdgeGateway/Controllers/EdgeGatewayController.cs).

It does three things:

1. Reads tenant identity from the request context (`X-Tenant-Id`).
2. Consumes a rate-limit token for the tenant using
   [`TenantTokenBucketRateLimiter`](../../../services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs).
3. Forwards the command to the ingestion service while preserving correlation and
   idempotency headers.

The response carries `X-RateLimit-Remaining`. If the tenant exceeds its budget, the gateway
returns `429` with a problem-details body instead of overloading downstream services.

**Why a separate edge service?** Tenant policy, rate limits, and downstream resilience are
cross-cutting concerns. Keeping them at the edge leaves domain services focused on their
own invariants.

## Step 2 — Ingestion guards the door with idempotency

The ingestion service owns the deduplication barrier in
[`IngestionOrchestrationUseCase`](../../../services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs).

The flow is:

1. **Look up** the `Idempotency-Key`.
   - If a completed receipt exists, return it immediately with `idempotentReplay = true`
     and HTTP `200`.
   - If another request owns an in-flight lock, return `409 DUPLICATE_IN_FLIGHT_REQUEST`.
2. **Acquire** a short-lived lock so two identical requests cannot both proceed.
3. **Execute** the fast path (risk + ledger or manual review).
4. **Complete** by caching the serialized receipt for 24 hours.
5. **Release** the lock on any failure so the client can retry.

That order matters. A retry arriving after a successful commit returns the stored receipt
instead of charging the customer twice. A retry arriving during execution is rejected as a
conflict instead of racing the first request.

The lock and cache mechanics are covered in
[Series 2, Part 5 — Two-Tier Near Cache Internals](../series-2-production-dotnet10-deep-dives/part-05-two-tier-near-cache-internals.md)
and the implementation lives in
[`DistributedIdempotencyService`](../../../libs/Delta.Cache/IdempotencyServices.cs).

## Step 3 — Risk evaluation runs before money moves

The ingestion use case builds a `RiskEvaluationRequest` and calls the risk engine.

[`ParallelRiskEvaluationService`](../../../services/Delta.RiskEngine/Services/ParallelRiskEvaluationService.cs)
evaluates three independent signals in parallel under a linked deadline:

| Signal | What it looks at | Typical effect |
| :--- | :--- | :--- |
| Account velocity | Rolling account volume | Spikes raise risk |
| Tenant rules | Cached tenant tier and region policy | Restricted tier or sanctioned region raises risk |
| Anomaly heuristics | Device fingerprint presence, amount, region | Unknown device or large amount raises risk |

A weighted score produces one of three sealed outcomes:

- `RiskDecision.Approved` — continue to the ledger.
- `RiskDecision.ManualReviewRequired` — return a queued receipt; **do not** touch balances.
- `RiskDecision.Rejected` — return HTTP `422` with a problem response.

If the deadline expires or the rule cache fails, the service degrades to
`ManualReviewRequired`, never to an approval. This is the **risk-before-mutation** invariant:
no ledger code runs until an approval is explicit.

## Step 4 — The ledger commits inside one transaction

For an approved payment, ingestion calls the ledger service with a generated transaction ID
and the correlation context.

[`LedgerCommandService`](../../../services/Delta.LedgerService/Services/LedgerCommandService.cs)
opens a database transaction and does three things atomically:

1. Loads or creates the account balance row and applies the amount using an optimistic
   version token.
2. Inserts an immutable ledger entry.
3. Stages an outbox event in the same transaction.

The transaction commits all three or none. There is no window where a balance changes
without a corresponding ledger entry or event row.

```text
BEGIN
  UPDATE account_balances SET balance = balance + 50.00, version = version + 1
    WHERE account_id = 'acct-alice' AND version = @expected;
  INSERT INTO ledger_entries (...);
  INSERT INTO outbox_events (...);
COMMIT
```

If two concurrent requests target the same account, the version check fails for one of them
and the service maps it to `409 OPTIMISTIC_LOCK_CONFLICT`. If the transaction ID already
exists, it maps to `409 DUPLICATE_TRANSACTION`.

The ingestion service receives the committed entry and returns `202 Accepted` with a
receipt (`APPROVED_AND_COMMITTED`). Idempotent replays of the same key return `200 OK` with
`idempotentReplay = true`.

## Step 5 — Events leave the database through the outbox

The ledger did not publish to Kafka directly. Instead, it committed an
[`OutboxEventEntity`](../../../libs/Delta.Outbox/OutboxEventEntity.cs) row in the same
transaction.

A hosted relay worker later:

1. Locks unpublished rows with `FOR UPDATE SKIP LOCKED` on PostgreSQL.
2. Publishes them to the `delta.transactions.validated` topic using a producer configured
   with `Acks=All` and idempotence.
3. Marks rows as published only after the broker acknowledges them.

This eliminates the dual-write bug: if Kafka is unavailable, rows stay unpublished and the
relay retries on a later pass. Downstream systems may see an event more than once, so
consumers are designed to be idempotent (at-least-once delivery, not magic exactly-once).

## Step 6 — Analytics is asynchronous

The stream processor consumes validated events and slices them into micro-batches. Each
micro-batch fans out in parallel to:

- **ScyllaDB** for per-tenant, per-day time-series telemetry,
- **ClickHouse** for columnar OLAP summaries,
- **Redis** for invalidating cached analytics entries.

Invalid or poisonous messages are routed to a dead-letter path so they cannot block valid
events behind them.

The query service serves dashboard requests from ClickHouse or a cached projection—never
by running live aggregations against the ledger database. This is the **CQRS read
isolation** invariant.

## What is synchronous and what is not

| Step | Path | Caller waits? |
| :--- | :--- | :---: |
| Rate limit and routing | Edge gateway | Yes |
| Idempotency check | Ingestion + Redis | Yes |
| Risk decision | Risk engine | Yes |
| Ledger commit + outbox stage | Ledger + PostgreSQL | Yes |
| Kafka publish | Outbox relay | No |
| Polyglot analytics writes | Stream processor | No |
| Dashboard queries | Query service + cache | On demand |

Keeping the synchronous path narrow lets the platform give a fast answer to checkout while
analytics catches up independently.

## Failure modes worth designing for

| Failure | Result |
| :--- | :--- |
| Client retries after success | `200` with stored receipt; no second charge |
| Duplicate request while first is in flight | `409 DUPLICATE_IN_FLIGHT_REQUEST` |
| Risk engine slow or rules cache unavailable | Manual-review fallback; no ledger mutation |
| Risk rejects | `422` problem response; no ledger mutation |
| Concurrent balance updates | One commits; other receives `409 OPTIMISTIC_LOCK_CONFLICT` |
| Kafka down | Outbox rows remain unpublished, retried later |
| Analytics store down | Stream sink degrades; checkouts continue |
| Poison Kafka message | Quarantined in DLQ / dead-letter table |

## Prove it

Run the ingestion tests, which cover the approved path, manual review, rejection,
idempotent replay, and in-flight duplicate behavior:

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

Then run the ledger tests to see balance accumulation, outbox staging, duplicate handling,
and optimistic concurrency configuration:

```bash
dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release
```

Read the tests alongside the implementation:
[`IngestionServiceTests.cs`](../../../tests/Delta.IngestionService.Tests/IngestionServiceTests.cs)
and [`LedgerServiceTests.cs`](../../../tests/Delta.LedgerService.Tests/LedgerServiceTests.cs).

## Design-defense questions

1. Why is idempotency implemented in ingestion rather than inside the ledger controller?
2. What happens to a retry if the first request acquired the idempotency lock and then the
   risk engine timed out?
3. Why does manual review return a receipt without calling the ledger?
4. Why is the outbox written in the same transaction as the ledger entry?
5. Which part of this flow would still be correct during a Kafka outage? Which part would
   stop?
6. Why does the analytics read path not query PostgreSQL directly?

## Next reading

- [Series 1, Part 1 — Service Boundaries That Hold](../series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)
- [Architecture deep dive](../../architecture/architecture-deep-dive.md)
- [Editorial roadmap](../00-editorial-roadmap.md) · [Master study guide](../01-mastery-curriculum-and-study-guide.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
