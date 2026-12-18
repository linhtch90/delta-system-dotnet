---
title: "Database & Batch Performance Physics: Keyset Pagination, Plans & Bulk Writes"
series: "series-3-reliability-performance-lab"
part: 5
level: "staff"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["data-performance"]
prerequisites: ["series-3/part-01"]
code_refs: ["services/Delta.BatchProcessor/Services/BatchJobs.cs", "services/Delta.BatchProcessor/Services/BatchRunners.cs", "services/Delta.BatchProcessor/Data/BatchDbContext.cs", "services/Delta.LedgerService/Data/LedgerDbContext.cs", "libs/Delta.Outbox/OutboxRelay.cs", "libs/Delta.Outbox/KafkaProducer.cs"]
tests: ["tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs", "tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs"]
evidence_commands: ["dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release"]
devto_tags: ["database", "dotnet", "performance", "batchprocessing"]
---

# Database & Batch Performance Physics: Keyset Pagination, Plans & Bulk Writes

> Batch performance is rarely about CPU. It is about row access patterns, transaction
> boundaries, network round trips, and write amplification. This article breaks down the
> database design choices in Delta System and how to verify them with plans and evidence.

## TL;DR

- Prefer keyset pagination (`seq > last_seen`) over `OFFSET` for large ordered scans.
- Index the exact predicate and ordering: `(batch_id, partition_bucket, item_seq)`.
- Commit in chunks; keep each chunk transaction short.
- Batch writes into multi-row statements/upserts instead of per-row round trips.
- Isolate poison-row writes in a separate context so rollback cannot erase audit records.
- Use provider-appropriate SQL for aggregates and locking; test plans against PostgreSQL.

## Access pattern first

The staging reader in
[`BulkTransactionPartitionJob`](../../../services/Delta.BatchProcessor/Services/BatchJobs.cs)
reads rows for one partition in insertion order:

```sql
SELECT item_seq, batch_id, partition_bucket, item_id, tenant_id, account_id,
       counterparty_id, amount, currency, region, risk_score, occurred_at
FROM batch_staging_items
WHERE batch_id = {0}
  AND partition_bucket = {1}
  AND item_seq > {2}
ORDER BY item_seq ASC
LIMIT {3}
```

The supporting index is:

```csharp
entity.HasIndex(e => new { e.BatchId, e.PartitionBucket, e.ItemSeq })
    .HasDatabaseName("idx_staging_keyset_seek");
```

This matches the predicate prefix and ordering, allowing an index range seek instead of a
full scan plus sort.

## Keyset vs OFFSET

| Query style | Work per page | Behavior as page number grows |
| :--- | :--- | :--- |
| `OFFSET n LIMIT m` | Scans and discards n rows | Degrades linearly; total \(O(N^2)\) over full scan |
| `WHERE seq > last ORDER BY seq LIMIT m` | Seeks to last index key | Roughly constant per page; total \(O(N)\) |

Keyset pagination is also more stable under concurrent inserts: rows skip only if they fall
outside the known key order, rather than shifting offsets.

Requirements: a unique or deterministically increasing sort key (`item_seq` identity) and a
matching index. For multi-tenant or partitioned scans include those predicates in the index.

## Chunk transactions and checkpoints

Each processed chunk:

1. Validates rows, collecting valid `LedgerEntryDto` values and isolating invalid ones.
2. Opens a new `DbContext` and transaction.
3. Upserts valid ledger entries with `INSERT ... ON CONFLICT (transaction_id) DO UPDATE`.
4. Updates partition progress (`last_seen_seq`, counters) in the same transaction.
5. Commits.

Why chunking matters:

- **Lock duration:** short transactions release row/table locks quickly.
- **Memory:** results are materialized in pages/chunks, not the whole batch.
- **Resume:** the checkpoint advances with each committed chunk.
- **Retry granularity:** transient failures retry one chunk, not the whole partition.

The page size is `max(50, chunkSize * 2)`, so one keyset page can feed multiple chunks without
re-querying the same boundary rows.

## Upserts instead of read-modify-write loops

Per-row pattern:

```text
for each row:
    SELECT existing?
    INSERT or UPDATE
```

This is 2 round trips per row minimum and race-prone under concurrency.

Delta uses a single statement per row inside the transaction:

```sql
INSERT INTO ledger_entries (...) VALUES (...)
ON CONFLICT (transaction_id) DO UPDATE SET ...
```

This is idempotent for chunk retries and reduces round trips. It still executes one SQL
statement per row; for very large batches, batched multi-row inserts or Npgsql binary COPY
would reduce wire overhead further. That optimization should be chosen with evidence—measure
statement round trips and network time first.

## Dead letters on isolated contexts

When a row fails validation, the job writes a dead-letter record through a new
`DbContext`/connection, independent of the chunk transaction.

Why: if the dead letter were written in the chunk transaction and the chunk rolled back, the
audit record would disappear. Isolated persistence mirrors an independent transaction
(`REQUIRES_NEW`) so skipped-row evidence survives.

Kafka DLQ publication is best-effort after the database write; if Kafka is down, the DB
record remains.

## Settlement aggregation

`DailySettlementRunner` uses explicit SQL for per-tenant sums/counts/averages instead of
loading rows into memory. It runs tenants in parallel with:

- bounded `MaxDegreeOfParallelism` (default 8),
- a deadline (`EodTimeoutSeconds`, default 30),
- one `DbContext` per tenant branch.

The trade-off: high parallelism increases database concurrency. Size it against available
connections/CPU; don't set it to the tenant count.

## Housekeeping: archive then delete

Outbox housekeeping runs two statements in one transaction:

```sql
INSERT INTO archived_outbox_events (...)
SELECT ... FROM outbox_events
WHERE published = TRUE AND published_at IS NOT NULL AND published_at <= @cutoff
ON CONFLICT (event_id) DO UPDATE SET archived_at = EXCLUDED.archived_at;

DELETE FROM outbox_events
WHERE published = TRUE AND published_at IS NOT NULL AND published_at <= @cutoff;
```

Notes:

- Both statements use the `(published, created_at)` index shape; verify plan on PostgreSQL.
- Large deletes create bloat and WAL; tune retention, batch size, and vacuum strategy.
- Archive-before-delete within a transaction avoids losing history if the process fails
  between steps.

## Provider-specific behavior and tests

SQLite is used for offline tests, but several behaviors differ from PostgreSQL:

- `SKIP LOCKED` is PostgreSQL-only; outbox relay has an in-memory fallback for SQLite.
- SQLite cannot `ORDER BY` `DateTimeOffset`; the relay orders in memory.
- SQLite decimal aggregation differs; settlement uses explicit SQL and provider conversions.
- Boolean literals and upsert syntax must be portable (`TRUE`, `ON CONFLICT`).
- Query plans are different; SQLite tests do not prove PostgreSQL index usage.

Design rule: write portable SQL where practical, isolate provider branches, and create
PostgreSQL evidence when changing performance-sensitive queries.

## Reading query plans

For a critical query, run `EXPLAIN (ANALYZE, BUFFERS)` against a realistically sized PostgreSQL
dataset and look for:

- `Index Scan`/`Index Only Scan` rather than `Seq Scan` on large tables,
- `Index Cond` matching `batch_id`, `partition_bucket`, `item_seq`,
- sort nodes absent when the index supplies order,
- low `Buffers: shared read` relative to rows examined,
- row estimates close to actuals.

Record the plan and dataset assumptions in an evidence record before publishing benchmark
claims.

## Round-trip economics

Common batch bottlenecks:

| Pattern | Cost | Better pattern |
| :--- | :--- | :--- |
| Query per row | N round trips | Batch query / join / keyset page |
| Update per row inside loop | N transactions | One transaction per chunk |
| Tiny chunk size | Commit overhead dominates | Tune chunk size with measurement |
| Huge chunk size | Long locks, big rollback, memory | Moderate chunks (hundreds to low thousands) |
| `OFFSET` deep pages | Re-scanning skipped rows | Keyset pagination |
| Per-event single-row insert | Wire + parse overhead | Multi-row insert / bulk copy where justified |

## Evidence and tests

```bash
dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Batch tests cover keyset reads, deterministic partitioning, chunk upserting, retries, and
dead-letter isolation on SQLite. The load/chaos suite includes a 50,000-row validation
throughput check (`BulkValidator_Sustains50kRecordThroughput`) that asserts a time ceiling;
it measures CPU validation, not database I/O.

For PostgreSQL-specific claims, create an evidence record with `EXPLAIN (ANALYZE, BUFFERS)`
output, table size, and query parameters.

## Design-defense questions

1. Why does keyset pagination require a stable unique sort key?
2. Why is checkpoint update inside the chunk transaction?
3. What would you change to reduce round trips further for very large batches?
4. Why is dead-letter persistence on a separate context important?
5. What does `EXPLAIN` need to show to prove an index is actually used?
6. Why can SQLite tests pass while a PostgreSQL performance regression ships?

## Next reading

- [Series 3, Part 1 — Benchmarking Honestly](part-01-benchmarking-honestly.md)
- [Series 1, Part 4 — Batch at Scale with Quartz.NET 4](../series-1-architecture-of-real-time-fintech/part-04-batch-at-scale-with-quartz.md)
- [Batch processing guide](../../developer-guide/07-high-performance-batch-processing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
