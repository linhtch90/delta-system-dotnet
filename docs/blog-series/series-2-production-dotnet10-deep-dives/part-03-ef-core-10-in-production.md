---
title: "EF Core 10 in Production: Concurrency Tokens, Explicit Transactions & Raw SQL"
series: "series-2-production-dotnet10-deep-dives"
part: 3
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["persistence-deep-dive"]
prerequisites: ["series-0/part-04"]
code_refs: ["services/Delta.LedgerService/Data/LedgerDbContext.cs", "services/Delta.LedgerService/Domain/LedgerEntities.cs", "services/Delta.LedgerService/Services/LedgerCommandService.cs", "services/Delta.BatchProcessor/Data/BatchDbContext.cs", "services/Delta.BatchProcessor/Services/BatchJobs.cs", "services/Delta.BatchProcessor/Services/BatchRunners.cs", "libs/Delta.Outbox/OutboxRelay.cs"]
tests: ["tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs", "tests/Delta.Outbox.Tests/OutboxTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release"]
devto_tags: ["dotnet", "efcore", "postgresql", "performance"]
---

# EF Core 10 in Production: Concurrency Tokens, Explicit Transactions & Raw SQL

> EF Core is an excellent default for transactional .NET services, but production systems
> need deliberate boundaries: where a transaction starts, how conflicts are detected, when
> raw SQL is justified, and how background jobs avoid sharing contexts across threads. This
> article covers the patterns used in Delta System.

## TL;DR

- Configure schema explicitly: snake_case names, precision, indexes, and concurrency tokens.
- Start transactions explicitly for multi-step financial writes.
- Use optimistic concurrency tokens at the database level and translate conflicts to `409`.
- Keep `DbContext` scoped to a unit of work; use `IDbContextFactory` in parallel workers.
- Use raw SQL where relational semantics matter: `SKIP LOCKED`, keyset pagination,
  `ON CONFLICT` upserts, and provider-specific aggregation.
- Test offline with SQLite, but validate concurrency-sensitive changes against PostgreSQL.

## Model configuration is part of the contract

[`LedgerDbContext`](../../../services/Delta.LedgerService/Data/LedgerDbContext.cs) maps
entities explicitly rather than relying on implicit conventions:

- table and column names are snake_case (`account_balances`, `transaction_id`),
- monetary values use `HasPrecision(19, 4)`,
- `Version` is marked `IsConcurrencyToken()`,
- indexes support the query patterns (`tenant_id`, `account_id`, `committed_at`),
- the outbox table is mapped through the shared `ConfigureDeltaOutbox` extension.

Being explicit prevents two classic production surprises: schema drift from renamed
properties and decimal values silently truncated to provider defaults.

## Transaction boundaries

For a ledger commit, the unit of work is three writes:

1. balance update or insert,
2. immutable ledger entry insert,
3. outbox event stage.

The service opens a transaction explicitly:

```csharp
await using var transaction =
    await _dbContext.Database.BeginTransactionAsync(cancellationToken);
// mutate balance, add ledger entry, stage outbox event
await _dbContext.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Why not rely on implicit transaction behavior? Explicit boundaries:

- make the critical section obvious in code review,
- let the outbox publisher verify an active transaction,
- guarantee rollback on any exception before commit,
- avoid accidental partial saves.

`SaveChangesAsync` is called once at the end of the transaction so the database sees the
writes as one batch. If a step fails, the `await using` disposal rolls back when commit did
not happen; the service also explicitly rolls back in catch paths before translating errors.

## Optimistic concurrency in practice

Concurrency tokens turn a lost-update problem into a detectable conflict.

```csharp
public decimal ApplyMovement(decimal delta, DateTimeOffset when)
{
    Balance = decimal.Round(Balance + delta, 4, MidpointRounding.ToEven);
    UpdatedAt = when;
    Version++;
    return Balance;
}
```

EF Core includes the original `Version` in the `UPDATE ... WHERE` predicate. If another
transaction incremented it, the update affects zero rows and EF throws
`DbUpdateConcurrencyException`.

Handling strategy in the service:

1. Roll back the transaction.
2. Translate to `409 OPTIMISTIC_LOCK_CONFLICT` with a clear message.
3. Let the caller retry with fresh state if appropriate—do not retry silently inside the
   same transaction.

### When to use pessimistic locking instead

An optimistic token is ideal when contention is low and retries are cheap. For hot accounts
or strict serialized updates, consider `SELECT ... FOR UPDATE` on PostgreSQL or a database
constraint/queue that serializes updates. The trade-off: pessimistic locks hold database
connections longer and complicate pool sizing under concurrency.

## Raw SQL: where LINQ stops being the right tool

EF Core translates a large surface area of LINQ, but some operations are clearer or only
correct as SQL.

### 1. Outbox claiming with `FOR UPDATE SKIP LOCKED`

PostgreSQL-specific locking is expressed through a raw command in
[`OutboxRelayCoordinator<TContext>`](../../../libs/Delta.Outbox/OutboxRelay.cs). Multiple
relay instances can poll concurrently without processing the same locked rows.

For SQLite tests, the same coordinator uses a LINQ fallback because SQLite does not support
`SKIP LOCKED` and cannot translate `DateTimeOffset` ordering. Ordering happens in memory
after fetching unpublished rows.

Lesson: abstract provider-specific operations behind explicit branches and test both
semantics where practical.

### 2. Keyset pagination in batch jobs

[`BulkTransactionPartitionJob`](../../../services/Delta.BatchProcessor/Services/BatchJobs.cs)
reads staged rows with:

```sql
SELECT ...
FROM batch_staging_items
WHERE batch_id = {0} AND partition_bucket = {1} AND item_seq > {2}
ORDER BY item_seq ASC
LIMIT {3}
```

This is \(O(1)\) index seek per page after the first. An `OFFSET` query degrades as pages
advance and competes with concurrent inserts. The matching composite index is part of the
model configuration.

### 3. Upserts for batch writes

Batch chunks write ledger entries with `INSERT ... ON CONFLICT (transaction_id) DO UPDATE`.
This makes chunk reprocessing idempotent and reduces round-trips compared with
select-then-insert loops. It works on PostgreSQL and modern SQLite with the same syntax.

### 4. Aggregates where provider translation differs

Daily settlement uses a SQL aggregate query through ADO.NET in
[`BatchRunners.cs`](../../../services/Delta.BatchProcessor/Services/BatchRunners.cs). SQLite’s
EF provider does not translate decimal `SUM`/`AVG` reliably; explicit SQL keeps the aggregate
portable and returns one row per tenant instead of loading all ledger rows into memory.

## `DbContext` lifetime in parallel workers

A single `DbContext` is not thread-safe. Rules used in Delta:

- **HTTP request path:** scoped `DbContext` injected into the service.
- **Quartz jobs and parallel work:** `IDbContextFactory<BatchDbContext>` creates a fresh
  context per logical unit of work.
- **Outbox relay:** creates a scope per pass and resolves the host context inside it.
- **Settlement tenant fan-out:** each parallel tenant branch creates its own context.

Never capture a context from a factory in one thread and use it concurrently from another.
Also avoid long-lived tracking contexts in workers; use `AsNoTracking()` for reads that do
not update, and dispose contexts promptly.

## Mapping raw SQL safely

- Prefer `ExecuteSqlInterpolatedAsync`/`FromSqlRaw` parameterization, never string
  concatenation of user input.
- For `FromSqlRaw` on a `DbSet`, call `AsNoTracking()` after `FromSqlRaw` (the query root must
  be the `DbSet`).
- Map only columns needed by the query when using `SqlQuery` projections, or map entities
  fully when mutation is required.
- Beware provider differences in `LIMIT`, boolean literals (`TRUE`), `RETURNING`, and
  timestamp handling.

## Testing persistence offline and online

Offline tests use SQLite in-memory connections and call `EnsureCreated`:

- fast and deterministic in CI without Docker,
- exercises EF model mapping, service logic, and SQL syntax for common constructs,
- verifies concurrency-token configuration.

SQLite does not prove:

- PostgreSQL row-level locks under real contention,
- `SKIP LOCKED` behavior with concurrent connections,
- PostgreSQL query plans for keyset indexes,
- exact timestamp/decimal semantics under load.

Add PostgreSQL integration tests (local compose or Testcontainers) when changing locking,
isolation, or query-plan-sensitive code. Record those experiments with an evidence record
when they support article claims.

## Failure mapping

| Condition | Exception | Response/behavior |
| :--- | :--- | :--- |
| Duplicate transaction ID | Provider unique violation → `DbUpdateException` | `409 DUPLICATE_TRANSACTION` |
| Concurrent balance change | `DbUpdateConcurrencyException` | `409 OPTIMISTIC_LOCK_CONFLICT` |
| Transaction not active for outbox | `InvalidOperationException` | Fail fast in tests |
| Unhandled DB error | Provider exception | Roll back; error handler maps `500` |
| SQLite ordering limitation | Translation exception | In-memory SQLite fallback path |

## Prove it

```bash
dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release
dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release
dotnet test tests/Delta.Outbox.Tests/Delta.Outbox.Tests.csproj -c Release
```

The ledger suite asserts optimistic concurrency configuration and transaction behavior; the
batch suite exercises keyset reads and upserts; the outbox suite proves rollback visibility
and mandatory-transaction enforcement.

## Design-defense questions

1. Why does the ledger service increment `Version` in the entity method instead of relying on
   a database trigger?
2. What isolation level does the default database transaction use, and when would you need a
   stricter one?
3. Why is a `DbContext` unsuitable for sharing across `Parallel.ForEachAsync` workers?
4. When is raw SQL better than LINQ, and what safety practices make it reviewable?
5. How would you prove a keyset query uses the composite index on PostgreSQL?
6. Why do SQLite tests miss some production failure modes?

## Next reading

- [Series 0, Part 4 — Persistence Without Surprises](../series-0-building-production-dotnet10-service/part-04-persistence-and-outbox.md)
- [Series 2, Part 4 — The Transactional Outbox in .NET](part-04-transactional-outbox-in-dotnet.md)
- [Series 3, Part 1 — Benchmarking Honestly](../series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
