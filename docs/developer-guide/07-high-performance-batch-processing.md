# 07 — High-Performance Batch Processing with Quartz.NET

`Delta.BatchProcessor` provides three production batch jobs on top of **Quartz.NET 4** and
a thin, explicit execution layer. This guide explains the model and its invariants.

---

## 1. Why Quartz.NET + a Thin Batch Layer

- **Quartz.NET** owns scheduling, cron triggers, cluster-safe trigger acquisition (via the
  PostgreSQL `AdoJobStore`), retry policies, execution history, and durable one-off typed
  jobs.
- **Delta** owns batch-specific semantics: execution metadata tables, staging, keyset
  readers, chunk sizing, per-chunk transactions, checkpointing, dead-letter quarantine, and
  settlement aggregation.

This split avoids building a custom scheduler while keeping Spring Batch-like data
semantics explicit and testable. See
[ADR-0002](../adr/0002-quartz-net-batch-orchestration.md).

---

## 2. Jobs

| Job | Launch | Purpose |
| :--- | :--- | :--- |
| `bulkTransactionIngestionJob` | On-demand (`POST /api/v1/batch/jobs/launch`) | Stage + partitioned keyset ingestion into ledger |
| `dailySettlementReconciliationJob` | Manual launch or Quartz cron `0 15 0 * * ?` UTC | Per-tenant EOD settlement reports and cache invalidation |
| `outboxHousekeepingJob` | Manual launch or Quartz cron `0 0 2 * * ?` UTC | Archive and prune eligible published outbox rows |

The original Kubernetes CronJob is intentionally not present: scheduling lives in Quartz so
it is cluster-safe and testable.

---

## 3. Bulk Ingestion Flow

1. **Stage inline items** — `BatchJobOrchestrationService.StageBulkItemsAsync` writes items
   in windows of `StagingMicroBatchSize` (default 2000). Each item is assigned to a bucket
   with deterministic FNV-1a hashing of `accountId` (falling back to `itemId`), so every
   process produces the same partition assignment. Defaults fill in missing tenant, currency,
   region, counterparty, item ID, and timestamp.
2. **Create execution metadata** — a `batch_job_executions` row is created in `RUNNING`
   state; one `batch_job_partitions` row per bucket is created in `PENDING` state.
3. **Schedule partition jobs** — one typed `BulkTransactionPartitionJob` per bucket is
   scheduled through Quartz as a one-off job with recovery requested.
4. **Per-partition execution**:
   - Resume from the persisted `last_seen_seq` checkpoint.
   - Read pages with keyset pagination (`item_seq > lastSeenSeq ORDER BY item_seq LIMIT
     chunkSize * 2`).
   - Validate each row with `BulkItemValidator`:
     - `amount > 0` and `<= 5,000,000`,
     - non-empty `accountId`,
     - region not `SANCTIONED_REGION`,
     - risk score `< 0.85`.
   - Invalid rows are counted as skipped and persisted to `batch_dead_letters` using a
     fresh `DbContext` (isolated from chunk rollback). If `Delta:Batch:KafkaDlqEnabled=true`
     they are also published to `delta.batch.dlq`.
   - Valid rows are written in chunks inside a transaction using an upsert on
     `transaction_id`, and the partition checkpoint/counters are updated in the same
     transaction.
   - Transient database errors retry up to twice with short backoff.
   - The skip limit (`Delta:Batch:SkipLimit`, default 100) caps skips per partition.
5. **Finalize** — when every partition is completed or failed, the execution row is finalized
   with aggregated counters. Any failed partition marks the execution `FAILED`.

---

## 4. Daily Settlement Flow

`DailySettlementRunner`:

1. Finds distinct tenants in `ledger_entries`.
2. Aggregates per tenant in SQL (count, total volume, average risk, high-risk count).
3. Runs tenants in parallel with `Parallel.ForEachAsync` bounded by
   `Delta:Batch:MaxParallelTenants` and a deadline of `Delta:Batch:EodTimeoutSeconds`.
4. Upserts `tenant_settlement_reports` keyed by `settlementId = "{date}:{tenantId}"`.
5. Invalidates analytics cache keys per tenant so the Query API reflects reconciled data.

---

## 5. Outbox Housekeeping Flow

`OutboxHousekeepingRunner`:

1. Uses the provided `cutoffEpochMillis` parameter or `now - retentionDays`.
2. In one transaction inserts eligible published rows into `archived_outbox_events`
   (idempotent on conflict) and deletes them from `outbox_events`.
3. Records archived/deleted counts on the execution row.

---

## 6. Quartz Configuration

| Setting | Default | Meaning |
| :--- | :--- | :--- |
| `Delta:Batch:RecurringEnabled` | `true` | Register UTC cron triggers at startup |
| `Delta:Batch:Quartz:PersistentEnabled` | `false` | Use PostgreSQL `AdoJobStore` with clustering |
| `Delta:Batch:Quartz:ProvisionSchema` | `false` | Let Quartz create its schema (dev only) |
| `ConnectionStrings:Quartz` | falls back to `Batch` connection | PostgreSQL connection for Quartz |
| `Delta:Batch:LaunchSyncWaitMillis` | `2000` | Optional wait in launch API for quick completion |
| `Delta:Batch:MaxParallelTenants` | `8` | Settlement tenant parallelism |
| `Delta:Batch:EodTimeoutSeconds` | `30` | Settlement deadline |
| `Delta:Batch:SkipLimit` | `100` | Max skipped rows per partition |
| `Delta:Batch:Housekeeping:RetentionDays` | `7` | Outbox retention |

Production relies on a pre-provisioned Quartz schema; see `deploy/quartz/README.md`.

---

## 7. API Semantics

`POST /api/v1/batch/jobs/launch`:

- Validates the job name (`UNKNOWN_BATCH_JOB` → 400).
- Stages inline items for bulk ingestion.
- Creates execution metadata and schedules work.
- Optionally waits up to `LaunchSyncWaitMillis` for completion.
- Returns `200` if `COMPLETED`, otherwise `202`.
- Scheduling failures map to `409 BATCH_JOB_LAUNCH_FAILED`.

`GET /api/v1/batch/executions/{id}` returns the execution DTO
(`executionId`, `jobName`, `status`, `exitCode`, counters, `durationMillis`, timestamps) or
`404 BATCH_EXECUTION_NOT_FOUND`.

`GET /api/v1/batch/settlements/{date}` returns settlement reports ordered by tenant.

---

## 8. Testing

`tests/Delta.BatchProcessor.Tests` exercises the full HTTP + Quartz + SQLite path:

- bulk launch with mixed valid/invalid items → completed execution, ledger entries written,
  dead letters persisted,
- unknown job → 400,
- daily settlement → per-tenant reports,
- outbox housekeeping → archival and pruning only for eligible rows,
- unknown execution → 404,
- deterministic bucketing and validator rules.

Continue to [05 — System Design & ADRs](05-system-design-architecture-and-adrs.md).
