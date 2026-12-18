---
title: "Stream Processing in .NET: Channels, Micro-Batches & Parallel Sink Fan-Out"
series: "series-2-production-dotnet10-deep-dives"
part: 6
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["streaming-deep-dive"]
prerequisites: ["series-0/part-06"]
code_refs: ["services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs", "services/Delta.StreamProcessor/Sinks/PolyglotAnalyticsSink.cs", "services/Delta.StreamProcessor/Sinks/SinkClients.cs", "services/Delta.StreamProcessor/Sinks/ScyllaCqlTelemetrySinkClient.cs", "services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs"]
tests: ["tests/Delta.StreamProcessor.Tests/StreamProcessorTests.cs", "tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs"]
evidence_commands: ["dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release"]
devto_tags: ["dotnet", "kafka", "streaming", "clickhouse"]
---

# Stream Processing in .NET: Channels, Micro-Batches & Parallel Sink Fan-Out

> The stream processor turns validated transaction events into analytical telemetry across
> multiple stores. This deep dive covers micro-batching, deadline-bounded parallel writes,
> poison-pill isolation, and the trade-offs of pushing to ClickHouse, ScyllaDB, and Redis in
> one pipeline.

## TL;DR

- The Kafka consumer uses manual commits and processes batches only after success.
- `Chunk(microBatchWindowSize)` slices events into predictable groups.
- A linked `CancellationTokenSource` imposes a per-micro-batch deadline on parallel sinks.
- Poison pills are validated, routed to a DLQ buffer/topic, and never block valid events.
- ClickHouse uses HTTP `JSONEachRow`; ScyllaDB uses partition-grouped batch statements;
  Redis invalidation drops stale cached summaries.
- Sink failure handling is explicit: degrade where possible, surface errors where retry is
  required.

## The pipeline

```text
Kafka topic: delta.transactions.validated
        │
        ▼
ValidatedTransactionKafkaConsumer   (BackgroundService, manual commit)
        │  micro-batches of raw JSON payloads
        ▼
ValidatedTransactionStreamProcessor
  ├─ validate + route poison pills to DLQ
  ├─ Chunk(microBatchSize)
  └─ Task.WhenAll with 5s linked deadline
        ├──► PolyglotAnalyticsSink.WriteScyllaTimeSeriesBatchAsync
        ├──► PolyglotAnalyticsSink.WriteClickHouseOlapBatchAsync
        └──► PolyglotAnalyticsSink.UpdateRedisAndInvalidateProjections
```

## Consumer loop and commit semantics

[`ValidatedTransactionKafkaConsumer`](../../../services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs):

- subscribes with a consumer group (`delta-stream-processor-group`),
- disables auto-commit and auto-offset-store,
- accumulates messages until `MicroBatchSize` is reached or the poll returns nothing,
- calls the processor and only then stores and commits the last offset.

```csharp
await _processor.ProcessRawBatchAsync(payloads, cancellationToken);
var last = pending[^1];
consumer.StoreOffset(last);
consumer.Commit(last);
pending.Clear();
```

If the processor throws, the catch block logs the error and the pending list is not committed.
This preserves at-least-once behavior: messages may be replayed after a failure.

Operational caution: the pending list and the DLQ buffer are in-memory and unbounded in the
current implementation. A sustained sink outage or poison flood requires monitoring and
backpressure; see the failure-mode section.

## Validation and poison-pill isolation

The processor deserializes each payload into `ValidatedTransactionEvent` and checks required
identifiers:

```csharp
var transactionEvent = DeltaJson.Deserialize<ValidatedTransactionEvent>(rawJson);
if (transactionEvent is null
    || string.IsNullOrWhiteSpace(transactionEvent.TransactionId)
    || string.IsNullOrWhiteSpace(transactionEvent.TenantId))
{
    throw new JsonException("Missing required transactionId or tenantId.");
}
```

On parse/validation failure:

1. Log the cause.
2. Add the raw payload to an in-memory DLQ buffer for inspection/tests.
3. Optionally publish to `delta.dlq` through `IDeltaMessageProducer` when configured.

Valid events continue processing. A malformed payload cannot wedge a partition forever.

## Micro-batching

Valid events are sliced with LINQ `Chunk`:

```csharp
foreach (var microBatch in validEvents.Chunk(_microBatchWindowSize))
{
    await FanOutMicroBatchInParallelAsync(microBatch, cancellationToken);
    processedCount += microBatch.Length;
}
```

Why micro-batch at all?

- ClickHouse prefers inserts containing many rows over one HTTP request per event.
- ScyllaDB batches amortize driver round trips.
- Redis invalidation can deduplicate tenants per batch.

Sizing is a trade-off: larger batches improve efficiency but increase per-batch latency and
memory. The size is configuration (`Delta:Stream:MicroBatchSize`, default 100), validated by
tests with a smaller batch size.

## Parallel fan-out with a deadline

Each micro-batch fans out to independent sinks with a linked cancellation token:

```csharp
using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
deadline.CancelAfter(TimeSpan.FromSeconds(5));

await Task.WhenAll(
    _polyglotSink.WriteScyllaTimeSeriesBatchAsync(microBatch, deadline.Token),
    _polyglotSink.WriteClickHouseOlapBatchAsync(microBatch, deadline.Token),
    Task.Run(() => _polyglotSink.UpdateRedisAndInvalidateProjections(microBatch), deadline.Token))
    .WaitAsync(deadline.Token);
```

What this gives:

- Total latency per micro-batch is bounded.
- A hung sink cannot hold the consumer indefinitely.
- All sink tasks are observed by `Task.WhenAll`.

What it does not give:

- Transactional atomicity across stores; one sink can succeed while another fails.
- Exactly-once delivery; duplicates may be replayed.
- Automatic compensation; consumers must be idempotent.

When the deadline fires for a non-caller cancellation, the processor raises an
`InvalidOperationException` so the consumer does not commit offsets.

## Sink adapters

### ClickHouse HTTP `JSONEachRow`

[`ClickHouseHttpSinkClient`](../../../services/Delta.StreamProcessor/Sinks/SinkClients.cs):

- initializes schema once using an interlocked flag (`CREATE DATABASE`, `CREATE TABLE ...
  ENGINE = MergeTree`),
- serializes each event as a JSON object line,
- posts NDJSON to `/?query=INSERT INTO delta_analytics.transaction_events FORMAT JSONEachRow`.

Why `JSONEachRow` over one massive JSON array? It is streaming-friendly, inspectable in logs,
and ClickHouse parses it efficiently.

### ScyllaDB partition-grouped batches

[`ScyllaCqlTelemetrySinkClient`](../../../services/Delta.StreamProcessor/Sinks/ScyllaCqlTelemetrySinkClient.cs):

- groups events by `(tenantId, bucketDay)`,
- binds a prepared `INSERT` into `delta_telemetry.events_by_tenant_day`,
- executes one batch per partition.

Grouping matters in wide-column stores: a batch touching one partition is an efficient
operation; a batch spanning many partitions is an anti-pattern. The implementation creates a
batch per tenant/day partition.

The `IScyllaBatchExecutor` abstraction keeps the grouping logic testable without a live
Scylla cluster.

### Redis invalidation

`UpdateRedisAndInvalidateProjections` invalidates the summary cache key for each distinct
tenant in the micro-batch:

```csharp
foreach (var tenantId in microBatch.Select(e => e.TenantId).Distinct(StringComparer.Ordinal))
{
    _nearCache.Invalidate(CacheKeyPrefixes.AnalyticsPrefix + tenantId);
}
```

This makes dashboard reads see fresh data after analytics writes, subject to cache/reload
timing.

## Degradation behavior

`PolyglotAnalyticsSink` wraps external clients:

- if Scylla write fails, events are appended to an in-memory partition buffer;
- if ClickHouse insert fails, per-tenant counts are maintained locally;
- the local buffers make tests deterministic and represent a degradation mode.

This does not make failures invisible: the sink logs warnings, and production alerting should
track sink failures and buffer growth. In a system where analytical data must be durable,
prefer retry/DLQ to unbounded local buffering.

## Failure modes and backpressure

| Failure | Current behavior | Operational improvement |
| :--- | :--- | :--- |
| Malformed event | DLQ buffer + optional DLQ topic | Alert on DLQ rate |
| ClickHouse/Scylla down | Local degradation buffer; warning | Bounded buffer + retry/backoff or DLQ |
| Sink slow beyond 5 s | Micro-batch fails; offsets not committed | Tune batch size/deadline; scale consumer |
| Poison flood | DLQ buffer grows | Bound DLQ and add alerting |
| Long sink outage | In-memory buffers grow | Add explicit backpressure or pausing consumer |
| Duplicate delivery | Reprocessed events | Idempotent sink keys/upserts |

## Prove it

```bash
dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Stream tests cover:

- micro-batch fan-out counts,
- poison-pill isolation into the DLQ buffer,
- ClickHouse schema initialization and NDJSON payload shape,
- Scylla grouping by tenant/day into separate batch calls,
- degradation to local buffers when external clients throw.

The load/chaos suite includes a 5,000-valid-event flood with poison pills to verify isolation
at scale relative to the processing loop.

## Design-defense questions

1. Why does the consumer commit offsets only after micro-batch processing?
2. What is the trade-off of a 5-second per-micro-batch deadline?
3. Why group Scylla writes by `(tenant_id, bucket_day)`?
4. How does `Task.WhenAll` interact with `CancellationTokenSource.CancelAfter`?
5. What failure modes are hidden by local degradation buffers, and how would you cap them?
6. How would you make ClickHouse writes deduplicated under at-least-once delivery?

## Next reading

- [Series 2, Part 4 — The Transactional Outbox in .NET](part-04-transactional-outbox-in-dotnet.md)
- [Series 1, Part 1 — Service Boundaries That Hold](../series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
