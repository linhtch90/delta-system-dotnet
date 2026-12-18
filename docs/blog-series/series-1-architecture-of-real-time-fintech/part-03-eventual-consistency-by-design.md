---
title: "Eventual Consistency by Design: Outbox → Kafka → ClickHouse & ScyllaDB"
series: "series-1-architecture-of-real-time-fintech"
part: 3
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["event-driven-architecture"]
prerequisites: ["series-1/part-02"]
code_refs: ["libs/Delta.Outbox/OutboxRelay.cs", "libs/Delta.Outbox/KafkaProducer.cs", "services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs", "services/Delta.StreamProcessor/Sinks/PolyglotAnalyticsSink.cs", "services/Delta.StreamProcessor/Sinks/SinkClients.cs", "services/Delta.QueryService/Services/AnalyticsQueryService.cs"]
tests: ["tests/Delta.Outbox.Tests/OutboxTests.cs", "tests/Delta.StreamProcessor.Tests/StreamProcessorTests.cs", "tests/Delta.QueryService.Tests/QueryServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release"]
devto_tags: ["architecture", "dotnet", "kafka", "cqrs"]
---

# Eventual Consistency by Design: Outbox → Kafka → ClickHouse & ScyllaDB

> The checkout path commits a transaction and returns. Everything else—analytics, telemetry,
> cache refresh—happens later. This article explains the asynchronous data pipeline, why it
> guarantees at-least-once delivery rather than magical exactly-once, and how each analytical
> store is used for what it does best.

## TL;DR

- The ledger commits the outbox row atomically with the transaction; a relay publishes it to
  Kafka.
- Kafka delivers at-least-once; consumers and sinks must be idempotent.
- The stream processor micro-batches events and fans out to ScyllaDB, ClickHouse, and Redis
  invalidation.
- The query service serves dashboards from analytical stores and a near cache, not from the
  OLTP ledger.
- Rebuildability is a feature: the read model can be regenerated from events.

## Pipeline stages

```text
PostgreSQL (ledger + outbox)
   │  commit (1 TX)
   ▼
OutboxRelayWorker (PeriodicTimer)
   │  claim unpublished rows
   ▼
Kafka producer (Acks.All, EnableIdempotence)
   │  topic: delta.transactions.validated
   ▼
ValidatedTransactionKafkaConsumer (manual commit)
   │  micro-batches
   ▼
ValidatedTransactionStreamProcessor
   ├─► ScyllaDB: delta_telemetry.events_by_tenant_day
   ├─► ClickHouse: delta_analytics.transaction_events
   └─► Redis near-cache invalidation
   ▼
QueryService (near-cached read model)
```

Each stage has a clear ownership boundary and a failure behavior.

## Stage 1: outbox relay

[`OutboxRelayWorker`](../../../libs/Delta.Outbox/OutboxRelay.cs) polls on a timer. The
coordinator claims unpublished rows, publishes each through
[`KafkaDeltaMessageProducer`](../../../libs/Delta.Outbox/KafkaProducer.cs), and marks rows
published after broker acknowledgment.

Producer durability settings:

- `Acks = Acks.All`,
- `EnableIdempotence = true`,
- message key = aggregate ID,
- headers carry correlation and tenant identifiers.

The guarantee: once the ledger transaction commits, the event is durably staged and will be
retried until the broker acknowledges it. Delivery to Kafka is **at-least-once**.

## Stage 2: consumer with manual commits

[`ValidatedTransactionKafkaConsumer`](../../../services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs)
runs as a `BackgroundService` with manual offset commits:

- consume messages into a batch,
- process the batch,
- store and commit the last offset only on success.

If processing fails, offsets are not committed and the batch is reprocessed later. This
means downstream processing must tolerate duplicates.

Consumer groups allow horizontal scaling: Kafka assigns partitions to consumer instances, so
the service can scale out with lag-based autoscaling (KEDA configuration is in
`deploy/k8s/delta-keda-scalers.yaml`).

## Stage 3: micro-batch and fan-out

[`ValidatedTransactionStreamProcessor`](../../../services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs)
splits valid events into micro-batches with `Chunk`. Each micro-batch runs sinks in parallel
under a 5-second linked deadline.

Poison pills (malformed JSON, missing identifiers) are separated before batching and routed to
a DLQ buffer / `delta.dlq` topic. One bad event cannot stall a partition.

## Why two analytical stores?

| Question | ClickHouse | ScyllaDB |
| :--- | :--- | :--- |
| Row shape | Wide event records | Time-series by tenant/day |
| Query pattern | Aggregations: counts, sums, quantiles, scans | Point/range reads for one tenant-day |
| Storage engine | Columnar `MergeTree` | Wide-column partition store |
| Example API | Tenant summary dashboard | Recent events for a tenant/day |
| Mutation model | Append; dedupe/merge at query or engine | Upsert by primary key |

The query service maps each question to the appropriate store rather than forcing one
database to serve both access patterns.

### ClickHouse schema and ingestion

`ClickHouseHttpSinkClient` initializes database/table lazily and inserts `JSONEachRow`
payloads over HTTP. The table is partitioned by month and ordered by
`(tenant_id, occurred_at, transaction_id)`, aligning storage with tenant/time queries.

### ScyllaDB schema and ingestion

`ScyllaCqlTelemetrySinkClient` groups each micro-batch by `(tenantId, bucketDay)` and
executes one batch per partition against `events_by_tenant_day`, whose primary key is
`((tenant_id, bucket_day), occurred_at, transaction_id)`.

Partition grouping is essential: wide-column batches spanning many partitions create
cross-node coordination and poor performance. One tenant-day per batch is efficient.

### Redis invalidation

After writes, the stream processor invalidates `delta:analytics:summary:{tenantId}` for each
affected tenant. The query service’s near cache reloads the next read.

## The query side: cache-aside with fallback

[`AnalyticsQueryService`](../../../services/Delta.QueryService/Services/AnalyticsQueryService.cs):

1. Checks the two-tier near cache (`delta:analytics:summary:{tenantId}`).
2. On miss, queries ClickHouse if enabled.
3. If ClickHouse is unavailable or disabled, uses a deterministic projection fallback.
4. Caches the serialized summary with a 1-minute TTL.

Telemetry reads query ScyllaDB with a clamped limit (1–1000). If Scylla is unavailable, the
API returns an empty list rather than failing the dashboard completely.

These fallbacks trade freshness and completeness for availability. In production, alerting
should make degraded mode visible.

## Consistency model

| Boundary | Guarantee | What can go wrong |
| :--- | :--- | :--- |
| Ledger transaction | Strong ACID for balance + entry + outbox | None within the transaction |
| Outbox → Kafka | At-least-once | Duplicate events, delayed delivery |
| Kafka → processor | At-least-once consumer offsets | Reprocessing on failure |
| Analytics stores | Eventually consistent | Brief lag behind checkout |
| Query cache | Bounded staleness (TTL + invalidation) | Stale reads until TTL or invalidation |

This is the right consistency model for dashboards. It would be wrong for balance checks;
those belong to the ledger’s API and database.

## Replay and rebuild

Because the read model is derived from events, operational recovery is possible:

1. Stop or scale down the stream processor.
2. Reset consumer offsets or replay a retained Kafka window.
3. Rebuild analytical tables or projections.
4. Invalidate caches for affected tenants.

Requirements for successful rebuild: durable event retention, idempotent sinks, and schema
compatibility for older event versions. Event evolution must be considered before changing
payload contracts.

## Failure and backpressure considerations

| Failure | Immediate behavior | Follow-up risk |
| :--- | :--- | :--- |
| Kafka broker down | Outbox rows accumulate | Relay lag; disk growth on outbox table |
| Stream processor down | Consumer lag grows | Dashboards stale |
| ClickHouse/Scylla down | Local degradation buffers in sink | Memory growth if outage is long |
| Poison pill flood | DLQ buffer/topic grows | Unbounded buffer growth |
| Redis down | Cache invalidation/lookup degrades | Query latency increase |
| Query service down | Dashboards fail | No impact on checkout |

Monitoring should track: unpublished outbox count and oldest age, consumer lag, sink error
rates, DLQ rate, and cache hit ratios. The current implementation’s in-memory degradation
buffers are a development/short-outage aid; production hardening should add bounded buffers
and retry/DLQ paths.

## Prove it

```bash
dotnet test tests/Delta.Outbox.Tests/Delta.Outbox.Tests.csproj -c Release
dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release
dotnet test tests/Delta.QueryService.Tests/Delta.QueryService.Tests.csproj -c Release
```

Tests cover outbox claim/publish/mark behavior, micro-batch fan-out, poison-pill isolation,
ClickHouse NDJSON shape, Scylla partition grouping, degradation when sinks fail, and query
caching/fallbacks.

## Design-defense questions

1. Why is exactly-once delivery not promised across the whole pipeline?
2. How would you make ClickHouse writes idempotent for duplicate Kafka deliveries?
3. Why group ScyllaDB writes by tenant/day? What happens if a batch spans partitions?
4. Which failures should be visible as degraded responses instead of errors?
5. What must be true before you can rebuild analytical tables from Kafka?
6. How would you detect that dashboards are consistently behind checkout?

## Next reading

- [Series 1, Part 2 — The Fast Path](part-02-the-fast-path.md)
- [Series 2, Part 6 — Stream Processing in .NET](../series-2-production-dotnet10-deep-dives/part-06-stream-processing-in-dotnet.md)
- [Architecture deep dive](../../architecture/architecture-deep-dive.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
