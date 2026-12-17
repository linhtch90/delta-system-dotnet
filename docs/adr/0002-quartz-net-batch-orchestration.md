# ADR-0002: Quartz.NET 4 for batch scheduling and orchestration

- **Status:** Accepted
- **Date:** 2026-12-18
- **Decision owners:** Delta System maintainers
- **Related:** ADR-0001

## Context

The original `ariel-batch-processor` uses Spring Batch for partitioned
transaction ingestion, fault-tolerant skipping to dead letters, checkpointed
key-set reads, daily settlement reconciliation, and outbox housekeeping. It
also uses Kubernetes CronJob/KEDA and a REST launch/status API.

The clone should use a proven .NET scheduling framework rather than a
home-grown scheduler, queue, and retry engine. The main candidates were:

- **Quartz.NET 4.x** — Apache-2.0, targets `net10.0`, provides a persistent
  clustered `AdoJobStore` (PostgreSQL supported), typed job input, retry
  policies, execution groups, OpenTelemetry, health checks, and operational
  tooling.
- **Hangfire** — LGPL-3.0 core and PostgreSQL storage packages, a
  competing-consumer job queue, but batch features are commercial (Pro) and
  its PostgreSQL storage is a community package with Npgsql compatibility
  considerations.

## Decision

Use **Quartz.NET 4.10.x** as the scheduler and orchestration infrastructure for
`Delta.BatchProcessor`, with a thin, explicit batch execution layer inside the
service for Spring Batch-like data semantics.

### Responsibilities

Quartz.NET owns:

- cron scheduling of `dailySettlementReconciliationJob` at 00:15 UTC and
  `outboxHousekeepingJob` during the off-peak window;
- cluster-safe trigger acquisition and execution across batch pods using the
  PostgreSQL `AdoJobStore`;
- per-trigger retry policies and execution history (when enabled);
- durable one-off typed jobs for on-demand launches and partition fan-out;
- lifecycle, health, and observability integration.

`Delta.BatchProcessor` owns:

- execution metadata tables: `batch_job_executions`, `batch_job_partitions`;
- domain tables: `batch_staging_items`, `ledger_entries`,
  `tenant_settlement_reports`, `batch_dead_letters`, `outbox_events`,
  `archived_outbox_events`;
- key-set staging reader, chunk sizing, per-chunk transactions, partition
  checkpoints, poison-pill validation, dead-letter persistence on isolated
  connections, and settlement aggregation;
- the `long` execution identifier exposed by the HTTP API and mapping to
  Quartz triggers/jobs.

This separation avoids pretending Quartz is a full batch framework while
still removing the need to build a scheduler, cluster lock manager, trigger
store, or retry engine.

### Scheduling model

- **Bulk ingestion** stages inline items synchronously, creates one partition
  row per deterministic bucket, and schedules one typed
  `BulkTransactionPartitionJob` per bucket. Each partition job resumes from
  its persisted `last_seen_seq` checkpoint after a restart.
- **Daily settlement** runs from a UTC cron trigger, fans out over tenants
  with a bounded degree of parallelism and deadline, and upserts settlement
  reports.
- **Outbox housekeeping** archives and prunes published outbox rows older
  than the retention cutoff in a transaction.
- Bulk partition jobs use a deterministic FNV-1a bucket hash so every process
  assigns the same item to the same partition bucket.
- Chunk-level transient failures are retried in-process; unrecoverable
  failures mark the partition and parent execution failed. Corrupt items are
  skipped up to a configurable skip limit and persisted to
  `batch_dead_letters` using a separate DbContext/transaction.

### API semantics

`POST /api/v1/batch/jobs/launch` creates the execution row, schedules work in
Quartz, optionally waits a configurable short interval for completion, and
returns `200` with a completed execution or `202` while running.
`GET /api/v1/batch/executions/{id}` reads Delta's own execution metadata.
`GET /api/v1/batch/settlements/{date}` reads materialized settlement reports.

### Deployment

- EOD scheduling moves into Quartz cron triggers; the original Kubernetes
  CronJob is removed from Delta manifests.
- Batch pods are Quartz cluster nodes. KEDA scales on pending partitions /
  execution backlog via a PostgreSQL query or CPU pressure.
- Production relies on a pre-provisioned Quartz PostgreSQL schema; development
  and tests may enable `ProvisionSchema()` or use the in-memory store.

## Consequences

- Batch pods can scale horizontally while sharing trigger ownership safely.
- Spring Batch's chunk/step abstractions do not exist verbatim; equivalent
  invariants are implemented and tested directly.
- Quartz schema upgrades must be managed with the application schema
  lifecycle and verified in integration tests.
- A future switch to Hangfire would replace Quartz scheduling and triggers
  while leaving the batch domain tables, readers, and validators intact.
