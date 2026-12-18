---
title: "Batch at Scale with Quartz.NET 4: Partitioned Ingestion, Settlement & Housekeeping"
series: "series-1-architecture-of-real-time-fintech"
part: 4
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["batch-architecture"]
prerequisites: ["series-1/part-03"]
code_refs: ["services/Delta.BatchProcessor/Services/BatchJobOrchestrationService.cs", "services/Delta.BatchProcessor/Services/BatchJobs.cs", "services/Delta.BatchProcessor/Services/BatchRunners.cs", "services/Delta.BatchProcessor/Services/BatchOptions.cs", "services/Delta.BatchProcessor/Data/BatchDbContext.cs", "docs/adr/0002-quartz-net-batch-orchestration.md"]
tests: ["tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs"]
evidence_commands: ["dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release"]
devto_tags: ["dotnet", "quartz", "batchprocessing", "architecture"]
---

# Batch at Scale with Quartz.NET 4: Partitioned Ingestion, Settlement & Housekeeping

> Stream processing handles continuous events; batch processing handles bulk files,
> reconciliation windows, and cleanup. This article explains how Delta System combines
> Quartz.NET 4 scheduling with explicit batch semantics: deterministic partitions, keyset
> pagination, checkpoints, fault isolation, and settlement.

## TL;DR

- Quartz.NET owns scheduling, cluster trigger ownership, retries, and durable typed jobs.
- The batch service owns domain tables, partitioning, keyset reads, chunk transactions,
  checkpoints, dead letters, and settlement.
- Bulk jobs are partitioned by a deterministic FNV-1a hash so any pod assigns the same item
  to the same bucket.
- Each partition resumes from `last_seen_seq` after a restart.
- Invalid rows are skipped up to a configurable limit and persisted to a dead-letter table
  on an isolated context; valid rows continue.
- Daily settlement and outbox housekeeping run from UTC cron triggers.

## Why Quartz instead of a custom scheduler

Batch jobs need more than a timer:

- avoid duplicate cron execution across replicas,
- persist job input and execution state,
- retry or recover interrupted runs,
- expose execution history/operations data,
- scale workers independently of HTTP pods.

Quartz.NET 4 provides those scheduling primitives. It does not provide chunk-oriented
processing semantics like Spring Batch, so Delta keeps a thin, explicit layer for staging,
keyset reads, chunk transactions, checkpoints, and dead-letter records. That trade-off is
recorded in [ADR-0002](../../adr/0002-quartz-net-batch-orchestration.md).

## The three jobs

| Job | Trigger | Purpose |
| :--- | :--- | :--- |
| `bulkTransactionIngestionJob` | On-demand `POST /api/v1/batch/jobs/launch` | Stage + partition bulk transaction ingestion into ledger entries |
| `dailySettlementReconciliationJob` | Cron `0 15 0 * * ?` UTC or manual launch | Per-tenant settlement reports and cache invalidation |
| `outboxHousekeepingJob` | Cron `0 0 2 * * ?` UTC or manual launch | Archive and prune eligible published outbox rows |

Quartz recurring jobs are thin dispatchers: they create an execution record and schedule the
typed one-off job that performs the work. This keeps on-demand and scheduled launches on the
same code path.

## Partitioning bulk ingestion

### Staging

Inline items are staged in windows (`StagingMicroBatchSize`, default 2000) into
`batch_staging_items`. During staging each item receives:

- a deterministic `partition_bucket`,
- a generated item ID if absent,
- defaults for tenant, currency, region, counterparty, and timestamp.

Bucket assignment:

```csharp
public static int Bucket(string? keySource, int buckets)
{
    var effectiveBuckets = Math.Max(1, buckets);
    if (string.IsNullOrEmpty(keySource)) return 0;

    uint hash = 2166136261;
    foreach (var character in keySource)
    {
        hash ^= character;
        hash *= 16777619;
    }
    return (int)(hash % (uint)effectiveBuckets);
}
```

Why FNV-1a? It is deterministic across processes and platforms. `string.GetHashCode()` is
randomized per process in .NET, so using it for partition assignment would make items jump
buckets between pods and restarts.

### Execution metadata

Launching a bulk job creates:

- one `batch_job_executions` row (`RUNNING`),
- one `batch_job_partitions` row per bucket (`PENDING`),
- one Quartz one-off job per bucket with typed input
  `(ExecutionId, BatchId, PartitionBucket, ChunkSize)`.

The HTTP API returns our numeric `executionId`, not a Quartz identifier.

## Reading and processing a partition

`BulkTransactionPartitionJob`:

1. Loads its partition row and starts from `last_seen_seq`.
2. Reads a page using keyset pagination:

```sql
SELECT ...
FROM batch_staging_items
WHERE batch_id = {0} AND partition_bucket = {1} AND item_seq > {2}
ORDER BY item_seq ASC
LIMIT {3}
```

3. Splits the page into chunks of `ChunkSize`.
4. Validates rows with `BulkItemValidator`:
   - amount `> 0` and `<= 5,000,000`,
   - account ID present,
   - region not `SANCTIONED_REGION`,
   - risk score `< 0.85`.
5. Valid rows are upserted into `ledger_entries` inside a per-chunk transaction; partition
   counters and `last_seen_seq` update in the same transaction.
6. Invalid rows increment skipped count, are persisted to `batch_dead_letters` using a
   separate `DbContext` (isolated from chunk rollback), and optionally published to
   `delta.batch.dlq`.
7. Transient provider errors retry up to twice with short backoff.
8. When all partitions are completed or failed, the orchestration service finalizes the
   execution with aggregated counters.

### Checkpoints and restart

Because `last_seen_seq` is updated in the same transaction as the ledger upserts, a crash
resumes at the last committed chunk boundary. Upserts make reprocessing the boundary chunk
safe if a retry occurs after a failure between commit and response.

### Skip limits

A configurable `SkipLimit` caps skipped rows per partition. Exceeding it fails the partition
and the execution—preventing a bad batch from silently discarding a large fraction of data.

## Closing steps

For each partition, the job updates its row and calls a finalizer. The finalizer aggregates
partition counters only when no partition is still pending or running. A failed partition
marks the whole execution failed even if other partitions succeeded, so operators see the
batch outcome clearly.

## Daily settlement

`DailySettlementRunner`:

1. Finds distinct tenants in the batch ledger table.
2. Runs `Parallel.ForEachAsync` across tenants with bounded parallelism
   (`MaxParallelTenants`) and a deadline (`EodTimeoutSeconds`).
3. For each tenant, aggregates count, total volume, average risk, and high-risk count using
   explicit SQL through a scoped context.
4. Upserts `tenant_settlement_reports` keyed by `settlementId = "{date}:{tenantId}"`.
5. Invalidates the analytics cache for each tenant so dashboards reflect reconciled data.

The parallel fan-out uses one `DbContext` per tenant branch from the factory. Sharing one
context across `Parallel.ForEachAsync` would be a thread-safety bug.

## Outbox housekeeping

`OutboxHousekeepingRunner` runs in a single transaction:

1. Compute cutoff from the provided epoch millis or retention days.
2. Insert eligible published rows into `archived_outbox_events` with `ON CONFLICT` handling.
3. Delete those rows from `outbox_events`.
4. Record archived/deleted counts on the execution row.

Housekeeping is deliberately separate from the relay. The relay handles delivery; this job
handles retention.

## Quartz configuration

| Setting | Default | Meaning |
| :--- | :---: | :--- |
| `Delta:Batch:RecurringEnabled` | true | Register UTC cron triggers |
| `Delta:Batch:Quartz:PersistentEnabled` | false | Use PostgreSQL clustered store |
| `Delta:Batch:Quartz:ProvisionSchema` | false | Create Quartz schema automatically (dev) |
| `ConnectionStrings:Quartz` | falls back to batch connection | Quartz PostgreSQL connection |
| `Delta:Batch:LaunchSyncWaitMillis` | 2000 | Launch API wait for quick completion |
| `Delta:Batch:SkipLimit` | 100 | Max skipped rows per partition |

Production should pre-provision the Quartz schema and run with `ProvisionSchema=false`; see
`deploy/quartz/README.md`. On Kubernetes, batch pods are Quartz cluster nodes; KEDA scales
based on pending/running partition rows.

## Failure modes

| Failure | Behavior |
| :--- | :--- |
| Worker crash mid-partition | Partition resumes from last checkpoint on retry |
| Kafka DLQ unavailable | Dead letter persisted to DB; broker publish deferred/logged |
| Corrupt row | Skipped and dead-lettered; valid rows continue |
| Skip limit exceeded | Partition failed; execution failed |
| Quota/DB contention | Transient errors retried twice, then fail partition |
| Quartz schema missing | Startup/scheduler failure; provision schema or disable persistence |
| Duplicate execution launch | Creates a new execution; batch IDs/upserts prevent duplicate ledger IDs |

## Prove it

```bash
dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release
```

Tests run the full HTTP + Quartz + SQLite path: bulk launch with valid and corrupt items,
settlement reports, housekeeping archival/pruning, unknown job `400`, unknown execution
`404`, deterministic bucketing, and validator rules.

The tests use in-memory Quartz scheduling; persistent clustered behavior requires a
PostgreSQL integration environment.

## Design-defense questions

1. Why use deterministic FNV-1a hashing instead of `string.GetHashCode()`?
2. How does the checkpoint transaction guarantee resume correctness?
3. Why persist dead letters in a separate `DbContext` instead of the chunk transaction?
4. What happens to a partition if the skip limit is exceeded, and why fail the execution?
5. Why does bulk ingestion use upserts if idempotency is already handled upstream?
6. How do on-demand and scheduled launches share execution metadata?

## Next reading

- [Series 1, Part 3 — Eventual Consistency by Design](part-03-eventual-consistency-by-design.md)
- [Batch processing guide](../../developer-guide/07-high-performance-batch-processing.md)
- [ADR-0002 — Quartz.NET batch orchestration](../../adr/0002-quartz-net-batch-orchestration.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
