# Delta System — Architecture Deep Dive

This document is the narrative companion to the diagrams in this folder and the ADRs.

## Visual Diagrams

### System architecture

![Delta System system architecture](system-architecture.svg)

### Fast-path transaction and streaming sequence

![Delta System fast path and streaming data flow](data-flow-sequence.svg)

### Scaling and resilience topology

![Delta System scaling and resilience topology](scaling-resilience-topology.svg)

## 1. Problem Statement

Delta processes high-volume, multi-tenant financial transactions with strict correctness
requirements:

1. At-most-once money movement under client retries.
2. Risk decisions before any ledger mutation.
3. No lost events between the ledger and downstream analytics.
4. Analytics isolation from the transactional store.
5. Batch processing that scales horizontally without lock contention.

The implementation adapts the proven architecture of Project Ariel to .NET 10 while keeping
its HTTP and behavioral contracts.

## 2. Service Boundaries

### Edge Gateway

- Owns the public routing surface and per-tenant rate limiting.
- Does not contain business logic; it forwards to typed downstream clients.
- Consumes tokens through the distributed KV abstraction and falls back to local in-process
  limits when Redis is unavailable.
- Rewrites replay vs new-work status codes based on the receipt returned by ingestion.

### Ingestion

- Owns the idempotency barrier around the fast path.
- Orchestrates risk and ledger calls, mapping decisions:
  - `Approved` → ledger commit → `APPROVED_AND_COMMITTED`
  - `ManualReviewRequired` → queued receipt, no ledger call
  - `Rejected` → `422` problem response
- Uses typed HTTP clients with mutation-safe resilience settings.

### Risk Engine

- Stateless decision service.
- Three factors computed concurrently within a linked deadline:
  - account velocity (local rolling counters),
  - tenant rules (near-cache lookup of tier and region policy),
  - anomaly heuristics (device fingerprint, amount, region).
- Weighted combination: `0.35 * velocity + 0.35 * rules + 0.30 * anomaly`, capped at `1.0`.
- Deadline or load failure returns `ManualReviewRequired`, never an approval.

### Ledger

- Authoritative transaction store.
- One database transaction per command:
  - load or create `account_balances` row, apply movement with optimistic versioning,
  - insert immutable `ledger_entries` row,
  - stage `outbox_events` row through `TransactionalOutboxPublisher`.
- Duplicate transaction IDs and concurrency conflicts return `409`.

### Outbox Relay

- Background hosted service.
- Claims unpublished rows using `FOR UPDATE SKIP LOCKED` on PostgreSQL, then publishes with a
  Kafka producer configured for acks-all and idempotence.
- Rows are marked published only after broker acknowledgment.

### Stream Processor

- Optional Kafka consumer (manual commits) slicing payloads into micro-batches.
- Parallel sink fan-out:
  - ScyllaDB partition-grouped unlogged batches,
  - ClickHouse `JSONEachRow` HTTP inserts,
  - near-cache invalidation per tenant.
- Poison pills are isolated to the DLQ.
- External sink failures degrade to local buffers so valid events continue.

### Query

- CQRS read side.
- Summary reads flow through `TwoTierNearCache`; the loader uses ClickHouse when enabled and
  falls back to a deterministic projection otherwise.
- Telemetry reads use ScyllaDB with limit clamping.
- Heavy aggregation never touches the live ledger database.

### Batch Processor

- Quartz.NET 4 owns scheduling and fan-out.
- Domain layer owns execution metadata, staging, keyset readers, chunk transactions,
  checkpoints, dead letters, settlement, and archival.
- Detailed flow: [07 — Batch Processing](../developer-guide/07-high-performance-batch-processing.md).

## 3. Cross-Cutting Concerns

### Request Context and Correlation

`CorrelationMiddleware` creates a `RequestContext` from inbound headers (or generates
values), echoes correlation/tenant headers, opens a logging scope, annotates the current
activity, and restores the previous `AsyncLocal` value when the request ends.
`CorrelationPropagationHandler` adds missing headers to outbound calls.

### Error Model

Business and downstream failures are mapped by `DeltaProblemDetailsExceptionHandler` to RFC
9457 problems with `errorCode`, `correlationId`, `tenantId`, and `timestamp` extensions.
Validation failures are produced by a custom `InvalidModelStateResponseFactory` with per-field
errors.

### Resilience

- Standard resilience pipeline on typed HTTP clients: attempt timeout, total timeout,
  circuit breaker, concurrency limiter, optional retry.
- Retries are disabled for mutation endpoints.
- Stream and risk fan-out use explicit linked deadlines.
- Cache/idempotency abstractions provide in-memory fallbacks for partial outages and offline
  tests.

### Data Stores

| Store | Data |
| :--- | :--- |
| PostgreSQL | Ledger balances/entries, outbox, batch staging/executions/dead letters/settlements, archived outbox, Quartz cluster store |
| Valkey/Redis | Idempotency records, rate-limit windows, near-cache L2, invalidation pub/sub |
| Kafka | `delta.transactions.validated`, `delta.dlq`, `delta.batch.dlq` |
| ScyllaDB | Time-series telemetry by `(tenant_id, bucket_day)` |
| ClickHouse | OLAP transaction events and summaries |

### Observability

- OTLP traces, metrics, and logs when `Delta:Observability:OtlpEnabled=true`.
- Custom `ActivitySource` and `Meter` named `Delta`.
- Health endpoints `/health`, `/health/live`, `/health/ready`.
- Grafana dashboards can query Prometheus and Loki provisioned by compose.

## 4. Deployment

- `deploy/docker/Dockerfile.dotnet10` builds any service with locked restore and ReadyToRun
  publish into a chiseled, non-root runtime image.
- `docker-compose.yml` runs the full local infrastructure stack.
- Kubernetes manifests include ingestion and batch deployments, health probes, HPA, and KEDA
  scalers.
- Batch pods run as Quartz cluster nodes; scheduled triggers replace the original CronJob.

## 5. Testing and Verification

- Per-module unit and integration tests.
- Architecture governance tests (`tests/Delta.Architecture.Tests`).
- Load/chaos benchmarks (`tests/Delta.LoadAndChaos.Tests`).
- External load scripts (`tests/load-test.sh`, `tests/k6/delta-scale.js`).
- CI runs restore, format, build, dependency audit, tests, and image builds.

See [06 — Performance, Load & Chaos](../developer-guide/06-performance-load-and-chaos-testing.md).
