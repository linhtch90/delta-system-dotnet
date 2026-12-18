---
title: "Events in Motion: Kafka Consumers, Background Workers & Quartz.NET Jobs"
series: "series-0-building-production-dotnet10-service"
part: 6
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["workers-basics"]
prerequisites: ["series-0/part-01"]
code_refs: ["services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs", "services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs", "services/Delta.BatchProcessor/Services/BatchJobOrchestrationService.cs", "services/Delta.BatchProcessor/Services/BatchJobs.cs", "services/Delta.BatchProcessor/Controllers/BatchJobController.cs"]
tests: ["tests/Delta.StreamProcessor.Tests/StreamProcessorTests.cs", "tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs"]
evidence_commands: ["dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release"]
devto_tags: ["dotnet", "kafka", "quartz", "backgroundjobs"]
---

# Events in Motion: Kafka Consumers, Background Workers & Quartz.NET Jobs

> Services do not only respond to HTTP. They consume events, process batches, and run
> scheduled maintenance. This article compares the background-work patterns used in Delta
> System: Kafka consumers in a `BackgroundService`, streaming micro-batches, and typed
> Quartz.NET jobs.

## TL;DR

- Use a `BackgroundService` for long-running loops such as Kafka consumption and outbox
  relay.
- Commit Kafka offsets only after processing succeeds; keep messages uncommitted on failure.
- Use `Chunk` micro-batches and parallel sink fan-out with a deadline for throughput.
- Use Quartz.NET for scheduled jobs and durable one-off jobs; it provides cron triggers,
  clustering, and job metadata.
- Jobs must be idempotent because both Kafka and job recovery can replay work.

## Four kinds of background work

| Kind | Example | Lifetime | Trigger |
| :--- | :--- | :--- | :--- |
| Continuous poller | Outbox relay, Kafka consumer | Process lifetime | Loop / timer |
| Event processor | Stream micro-batch processor | Per batch | Consumed messages |
| Scheduled job | Daily settlement, housekeeping | Per run | UTC cron trigger |
| On-demand job | Bulk ingestion launch | Per request | HTTP API → Quartz |

Confusing these leads to common bugs: running cron logic inside every pod without
coordination, blocking an HTTP request behind a long batch, or losing events because offsets
were committed too early.

## Kafka consumer: manual commits

[`ValidatedTransactionKafkaConsumer`](../../../services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs)
is a `BackgroundService` using Confluent.Kafka:

```csharp
var config = new ConsumerConfig
{
    BootstrapServers = _options.BootstrapServers,
    GroupId = _options.GroupId,
    AutoOffsetReset = AutoOffsetReset.Earliest,
    EnableAutoCommit = false,
    EnableAutoOffsetStore = false,
    MaxPollIntervalMs = 300000
};
```

Key decisions:

- **Manual commits.** Auto-commit can mark messages consumed before processing finishes.
  The consumer commits only after the processor succeeds for the batch.
- **Batch accumulation.** Messages are collected until `MicroBatchSize` is reached or no
  message arrives within the poll timeout.
- **Failure retention.** If processing throws, offsets are not committed; the consumer logs
  and retries on a later poll. Poison messages must be isolated by the processor to avoid a
  permanent retry loop.
- **Opt-in startup.** `Delta:Stream:KafkaListenerAutoStartup` defaults to false so tests and
  local services start without a broker.

### Stream micro-batching

[`ValidatedTransactionStreamProcessor`](../../../services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs):

1. Deserializes each raw JSON payload.
2. Validates required fields (`transactionId`, `tenantId`).
3. Routes malformed payloads to the DLQ path and a local DLQ buffer.
4. Slices valid events with `Chunk(microBatchWindowSize)`.
5. Fans out each micro-batch to sinks in parallel under a linked 5-second deadline.

```csharp
await Task.WhenAll(
    _polyglotSink.WriteScyllaTimeSeriesBatchAsync(microBatch, deadline.Token),
    _polyglotSink.WriteClickHouseOlapBatchAsync(microBatch, deadline.Token),
    Task.Run(() => _polyglotSink.UpdateRedisAndInvalidateProjections(microBatch), deadline.Token))
    .WaitAsync(deadline.Token);
```

The sinks (`ScyllaDB`, `ClickHouse`, `Redis` invalidation) degrade to local buffers when
external clients are unavailable, so a single sink failure does not necessarily drop valid
events. Poison-pill messages are separated rather than allowed to block valid traffic.

## Quartz.NET: scheduled and on-demand jobs

Quartz.NET 4 provides the scheduling and execution model for the batch processor:

- `IJob<TInput>` implementations with typed inputs,
- one-off jobs scheduled with an execution delay and identity,
- cron triggers for recurring jobs,
- persistent `AdoJobStore` for clustered deployments (optional; in-memory for tests/local),
- execution history and recovery flags.

### On-demand launch

[`BatchJobOrchestrationService`](../../../services/Delta.BatchProcessor/Services/BatchJobOrchestrationService.cs)
handles `POST /api/v1/batch/jobs/launch`:

1. Validate the job name (`UNKNOWN_BATCH_JOB` → `400`).
2. Stage inline items for bulk ingestion (deterministic partition buckets).
3. Insert execution metadata and partition rows.
4. Schedule typed Quartz jobs.
5. Optionally wait `LaunchSyncWaitMillis` for completion; return `200` if completed, else
   `202`.

Each job records counters (`recordsRead`, `recordsWritten`, `recordsSkipped`,
`partitionsExecuted`, `durationMillis`) in `batch_job_executions`. The controller exposes
execution status and settlement reports.

### Recurring jobs

Two UTC cron triggers are registered when `Delta:Batch:RecurringEnabled=true`:

| Job | Cron (UTC) | Purpose |
| :--- | :--- | :--- |
| `dailySettlementReconciliationJob` | `0 15 0 * * ?` (00:15) | Per-tenant settlement reports and cache invalidation |
| `outboxHousekeepingJob` | `0 0 2 * * ?` (02:00) | Archive and prune published outbox rows |

With a persistent Quartz store and clustering enabled, multiple batch pods share trigger
ownership without running the same scheduled job twice simultaneously.

### Job input and idempotency

Typed jobs like `BulkTransactionPartitionJob` receive a record input
(`ExecutionId`, `BatchId`, `PartitionBucket`, `ChunkSize`). Job execution is resumable:
progress is tracked through `last_seen_seq` checkpoints and counters.

Jobs should still be idempotent on retry. For example, bulk ledger writes use
`ON CONFLICT (transaction_id) DO UPDATE`, and settlement upserts by
`settlement_id = "{date}:{tenantId}"`.

## Comparing BackgroundService and Quartz

| Requirement | BackgroundService | Quartz.NET |
| :--- | :---: | :---: |
| Continuous polling loop | Strong fit | Not the goal |
| Cron schedule | Manual timer logic | Built-in cron triggers |
| Cluster-safe single execution | Not provided | Persistent clustered store |
| Typed durable job input | Manual serialization | Supported |
| Job history/retries | Custom | Supported |
| Offline tests | Simple | In-memory store |

Use each for what it is designed to do: `BackgroundService` for streams and relays, Quartz
for scheduled and durable batch work.

## Failure modes

| Failure | Where handled | Behavior |
| :--- | :--- | :--- |
| Kafka broker unavailable | Consumer loop | Logs consume errors; retries |
| Poison message | Stream processor | DLQ buffer/topic; valid batch continues |
| Sink unavailable | Polyglot sink | Local degradation buffer or error propagation |
| Job partition fails | Quartz job + orchestration | Partition/execution marked failed; error logged |
| Unknown job name | Controller/service | `400 UNKNOWN_BATCH_JOB` |
| Quartz persistent store not provisioned | Startup/scheduler | Startup failure; provision schema or disable persistence |

## Prove it

```bash
dotnet test tests/Delta.StreamProcessor.Tests/Delta.StreamProcessor.Tests.csproj -c Release
dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release
```

Stream tests cover micro-batch fan-out, poison-pill DLQ isolation, ClickHouse NDJSON
formatting, Scylla partition grouping, and sink degradation. Batch tests cover bulk launch
with mixed valid/invalid items, settlement reports, housekeeping archival, unknown jobs, and
deterministic partitioning.

## Design-defense questions

1. Why is manual offset commit required for at-least-once stream processing?
2. What happens to a poison message if the processor does not isolate it?
3. Why use Quartz for scheduled jobs instead of `Task.Delay` in each pod?
4. How does a batch partition resume after a pod crash?
5. Why is a bulk ledger upsert safe when a partition job retries?
6. What is the trade-off between `LaunchSyncWaitMillis` polling and a purely asynchronous
   launch API?

## Next reading

- [Series 0, Part 5 — Redis for Payments](part-05-redis-for-payments.md)
- [Series 1, Part 1 — Service Boundaries That Hold](../series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)
- [Batch processing guide](../../developer-guide/07-high-performance-batch-processing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
