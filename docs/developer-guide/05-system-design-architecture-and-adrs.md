# 05 — System Design, Architecture & ADRs

This guide explains the design decisions behind Delta System and how they relate to the
architecture documents and ADRs.

---

## 1. Design Goals

| Goal | How Delta achieves it |
| :--- | :--- |
| Correctness under retries | Idempotency barrier with atomic lock/complete/release |
| No money movement without risk approval | Explicit decision switch before ledger calls |
| No lost or phantom events | Transactional outbox written in the same ACID transaction |
| Stable checkout latency under analytics load | CQRS read model isolated from live ledger |
| Resilient downstream calls | Timeout/circuit-breaker/concurrency limits; no retry on mutations |
| Horizontal batch scale | Quartz.NET clustered store + deterministic partition buckets |
| Operator visibility | Correlation IDs, structured problem responses, OTLP traces/metrics/logs |

---

## 2. Runtime Topology

```plantuml
@startuml
skinparam componentStyle rectangle

actor Client
component "Delta.EdgeGateway :8080" as GW
component "Delta.IngestionService :8081" as ING
component "Delta.RiskEngine :8082" as RISK
component "Delta.LedgerService :8083" as LEDGER
component "Delta.StreamProcessor :8084" as STREAM
component "Delta.QueryService :8085" as QUERY
component "Delta.BatchProcessor :8086" as BATCH

database "PostgreSQL" as PG
database "Valkey / Redis" as REDIS
queue "Kafka" as KAFKA
database "ScyllaDB" as SCYLLA
database "ClickHouse" as CH

Client --> GW : HTTP
GW --> ING : transactions
GW --> QUERY : analytics
GW --> BATCH : batch API
ING --> RISK : risk decision
ING --> LEDGER : approved commit
ING --> REDIS : idempotency keys
GW --> REDIS : rate limit
LEDGER --> PG : ledger + outbox (1 TX)
LEDGER --> KAFKA : outbox relay
KAFKA --> STREAM : validated events
STREAM --> SCYLLA : time-series batches
STREAM --> CH : OLAP micro-batches
STREAM --> REDIS : cache invalidation
QUERY --> CH : summaries
QUERY --> SCYLLA : telemetry
QUERY --> REDIS : near cache L2
BATCH --> PG : staged rows / executions
BATCH --> KAFKA : batch DLQ
@enduml
```

Full diagrams are in `docs/architecture/` (`.puml` sources). The narrative version is in
[`architecture-deep-dive.md`](../architecture/architecture-deep-dive.md).

---

## 3. Key Decisions

### 3.1 Classic controllers, not minimal APIs

Business endpoints are `[ApiController]` classes. This matches Project Ariel's controller
structure, keeps routing/validation attributes declarative, and makes the codebase easy to
navigate for .NET teams. Minimal API usage is limited to infrastructure health endpoints
mapped from a shared extension.

### 3.2 `AsyncLocal` request context instead of `ScopedValue`

Java 25's `ScopedValue` has no direct .NET equivalent. `RequestContextHolder` stores an
immutable `RequestContext` in `AsyncLocal<T>` with a disposable scope, so it flows across
`await`, `Task.WhenAll`, and background continuations started within the scope. The scope
is cleaned up deterministically.

### 3.3 `Task.WhenAll` + linked deadlines instead of `StructuredTaskScope`

Risk evaluation and stream sink fan-out run in parallel tasks. A linked
`CancellationTokenSource` enforces the deadline. Failure handling is explicit: risk returns
a manual-review fallback decision; stream processing surfaces an error whose offsets are not
committed.

### 3.4 Resilience without mutation retries

Typed HTTP clients use the standard resilience pipeline:
- attempt timeout (750 ms), total timeout (2 s),
- circuit breaker,
- concurrency limiter,
- retries disabled for money-mutating calls and enabled only for idempotent reads.

### 3.5 EF Core with explicit transactions and SQL where needed

- EF Core maps entities, concurrency tokens, and the shared outbox model.
- `LedgerCommandService` starts a transaction explicitly, stages the outbox event through
  `TransactionalOutboxPublisher` (which throws without an active transaction), and commits.
- PostgreSQL-specific paths use raw SQL: `FOR UPDATE SKIP LOCKED` in the outbox relay,
  `ON CONFLICT` upserts in batch processing, keyset queries with `LIMIT`.
- SQLite support is a testing/offline fallback with equivalent behavior where possible.

### 3.6 Serializer strategy

`DeltaJson.Options` combines source-generated `DeltaJsonContext` metadata with the default
reflection resolver. `RiskDecision` is serialized by a `JsonConverterFactory` attached to
the base and derived records so both polymorphic and concrete runtime serialization emit the
`status` discriminator.

### 3.7 Configuration by environment with safe defaults

Optional dependencies (Kafka listener, ClickHouse, ScyllaDB, Quartz persistent store,
outbox relay) default to disabled so tests and local runs work without Docker. Compose and
Kubernetes enable them.

### 3.8 Batch orchestration with Quartz.NET 4

See [ADR-0002](../adr/0002-quartz-net-batch-orchestration.md). Quartz owns cron scheduling,
cluster trigger ownership, retries, execution history, and one-off fan-out jobs.
`Delta.BatchProcessor` owns domain tables, staging, keyset readers, chunk transactions,
checkpointing, dead letters, and settlement aggregation.

### 3.9 Observability

OpenTelemetry .NET collects traces, metrics, and logs. Correlation and tenant IDs are added
to log scopes and activity tags. With `OtlpEnabled=true`, data is exported over OTLP gRPC to
the collector; Prometheus scrapes the collector's exporter. In production the collector
forwards logs to Loki.

---

## 4. Failure Modes and Behavior

| Failure | Behavior |
| :--- | :--- |
| Risk Engine unavailable | Typed client/resilience errors propagate; ingestion releases the idempotency lock |
| Risk evaluation slow | Deadline cancels work → `ManualReviewRequired("TIMEOUT_FALLBACK_QUEUE")` |
| Duplicate request in flight | `409 IDEMPOTENCY_IN_PROGRESS`/`DUPLICATE_IN_FLIGHT_REQUEST` |
| Ledger duplicate transaction | `409 DUPLICATE_TRANSACTION` |
| Optimistic concurrent balance update | `409 OPTIMISTIC_LOCK_CONFLICT` |
| Downstream 4xx/5xx via gateway | Forwarded with original status as problem details |
| Redis rate limiter failure | Local in-process fixed-window fallback |
| Redis cache failure | Single-flight loader bypasses L2; L1 still serves |
| ClickHouse/Scylla unavailable | Query returns projection; stream sink falls back to local buffers |
| Poison-pill Kafka payload | Routed to `delta.dlq` and tracked in the DLQ buffer |
| Corrupt staged batch row | Skipped up to skip limit, persisted to `batch_dead_letters`, published to `delta.batch.dlq` once |
| Partition job restart | Resumes from persisted `last_seen_seq` |

---

## 5. ADR Index

| ADR | Title |
| :--- | :--- |
| [0001](../adr/0001-dotnet10-architecture-and-platform-mapping.md) | .NET 10 architecture and framework mapping |
| [0002](../adr/0002-quartz-net-batch-orchestration.md) | Quartz.NET 4 for batch scheduling and orchestration |

When proposing a significant change (new store, scheduler, protocol, or consistency model),
add an ADR with context, decision, consequences, and update this index.

Continue with [06 — Performance, Load & Chaos Testing](06-performance-load-and-chaos-testing.md).
