# Delta System Glossary

| Term | Meaning |
| :--- | :--- |
| **Tenant** | Partner organization identified by `X-Tenant-Id`; isolation boundary for rate limits, cache keys, and analytics. |
| **Correlation ID** | Identifier carried in `X-Correlation-Id` across HTTP calls, logs, events, and spans. |
| **Idempotency Key** | Client-supplied key in `Idempotency-Key`; guarantees at-most-once ledger mutation with receipt replay. |
| **Transaction Command** | Inbound request describing a transfer between `accountId` and `counterpartyId`. |
| **Velocity** | Rolling account activity used as a fraud signal in risk evaluation. |
| **Risk Decision** | Sealed decision result: `Approved`, `Rejected`, or `ManualReviewRequired`. |
| **Ledger Entry** | Immutable accounting row committed once risk approval is received. |
| **Optimistic Concurrency** | Version-token check that rejects concurrent balance updates with `409 OPTIMISTIC_LOCK_CONFLICT`. |
| **Transactional Outbox** | Table written in the same database transaction as a domain change; relayed to Kafka afterwards. |
| **At-Least-Once Delivery** | Outbox/Kafka semantics where consumers must tolerate duplicate deliveries. |
| **Dead Letter Queue (DLQ)** | Topic or table holding unprocessable messages for inspection without blocking valid work. |
| **Near Cache** | Two-tier cache: in-process L1 (`IMemoryCache`) plus shared L2 (`StackExchange.Redis`). |
| **Single-Flight** | Coalescing concurrent cache misses so one loader executes per key. |
| **CQRS** | Separation of write models from read-optimized query APIs. |
| **Cron Trigger** | Quartz scheduled trigger using UTC cron expressions. |
| **Partition Bucket** | Deterministic shard of staged batch rows assigned by FNV-1a hash. |
| **Keyset Pagination** | Reading ordered rows with `WHERE sequence > last_seen` instead of `OFFSET`. |
| **Checkpoint** | Persisted progress marker allowing a batch partition to resume after restart. |
| **Bulkhead / Concurrency Limiter** | Isolation limit preventing one dependency or tenant from exhausting shared capacity. |
| **RFC 9457 Problem Details** | Standard `application/problem+json` error response used across services. |
| **OTLP** | OpenTelemetry protocol used to export traces, metrics, and logs to the collector. |
