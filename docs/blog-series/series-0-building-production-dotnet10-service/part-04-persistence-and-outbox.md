---
title: "Persistence Without Surprises: EF Core Transactions & the Transactional Outbox"
series: "series-0-building-production-dotnet10-service"
part: 4
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["transaction-basics"]
prerequisites: ["series-0/part-02"]
code_refs: ["services/Delta.LedgerService/Services/LedgerCommandService.cs", "services/Delta.LedgerService/Data/LedgerDbContext.cs", "services/Delta.LedgerService/Domain/LedgerEntities.cs", "libs/Delta.Outbox/TransactionalOutboxPublisher.cs", "libs/Delta.Outbox/OutboxEventEntity.cs"]
tests: ["tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.Outbox.Tests/OutboxTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release"]
devto_tags: ["dotnet", "efcore", "postgresql", "architecture"]
---

# Persistence Without Surprises: EF Core Transactions & the Transactional Outbox

> The ledger must never change a balance without recording an entry or emitting an event.
> This article walks through the transaction boundary in Delta System and shows how EF Core,
> optimistic concurrency, and a transactional outbox work together.

## TL;DR

- Open a database transaction explicitly around the whole ledger command.
- Update the balance with an optimistic concurrency token; map conflicts to `409`.
- Insert the immutable ledger entry and stage an outbox row in the same transaction.
- `TransactionalOutboxPublisher` refuses to run without an active transaction.
- Only commit after all three changes are staged; roll back on any failure.
- Deliver events asynchronously; consumers must tolerate at-least-once delivery.

## The problem: dual writes lose data

A payment commit needs to do two things:

1. Change the authoritative balance and record the ledger entry.
2. Notify downstream systems that the transaction was validated.

The tempting implementation writes to the database and then sends to Kafka:

```csharp
await _db.SaveChangesAsync(cancellationToken);
await _kafka.ProduceAsync("delta.transactions.validated", payload, cancellationToken);
```

This has two failure windows:

- **Database commits, Kafka fails:** the ledger changed but downstream analytics never hear
  about it.
- **Kafka succeeds, database commit fails/rolls back:** downstream saw an event for money
  that never moved.

Retries do not fix this; they just decide which inconsistency you get.

## The ledger transaction

[`LedgerCommandService`](../../../services/Delta.LedgerService/Services/LedgerCommandService.cs)
opens a transaction and performs the work inside it:

```csharp
await using var transaction =
    await _dbContext.Database.BeginTransactionAsync(cancellationToken);

var account = await _dbContext.AccountBalances
    .FirstOrDefaultAsync(a => a.AccountId == command.AccountId, cancellationToken);

if (account is null)
{
    account = new AccountBalanceEntity { /* new account */ };
    _dbContext.AccountBalances.Add(account);
}

var newBalance = account.ApplyMovement(command.Amount, now);

_dbContext.LedgerEntries.Add(new LedgerEntryEntity
{
    TransactionId = transactionId,
    // ...
    ResultingBalance = newBalance,
    CommittedAt = now
});

var outboxEvent = OutboxEventEntity.ForTransaction(domainEvent, context, now);
_outboxPublisher.Publish(outboxEvent, _dbContext);

await _dbContext.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Key properties:

- One `DbContext` instance participates in the transaction.
- `SaveChangesAsync` persists the balance change, ledger entry, and outbox row together.
- `CommitAsync` makes all or none visible.
- The database transaction is explicit, so the outbox publisher can assert it exists.

## Optimistic concurrency

Two concurrent transactions against the same account would otherwise lose an update:
both read balance `100`, both add `50`, both write `150` when the balance should be `200`.

[`AccountBalanceEntity`](../../../services/Delta.LedgerService/Domain/LedgerEntities.cs)
has a `Version` property configured as a concurrency token:

```csharp
entity.Property(e => e.Version)
    .HasColumnName("version")
    .IsConcurrencyToken()
    .IsRequired();
```

`ApplyMovement` increments the version. EF Core adds the original version to the `UPDATE`
`WHERE` clause; if another transaction already changed the row, zero rows match and
`SaveChangesAsync` throws `DbUpdateConcurrencyException`.

The service catches it, rolls back, and maps the condition:

```csharp
throw new DeltaBusinessException(
    HttpStatusCode.Conflict,
    "OPTIMISTIC_LOCK_CONFLICT",
    "Account balance was modified concurrently; retry the command.",
    exception);
```

Lesson: correctness under concurrent updates is the database’s job. A database-level check
beats a distributed lock.

## The outbox publisher enforces the rule

A shared library helper could be called at the wrong time. Delta makes the wrong call fail
fast:

```csharp
public void Publish(OutboxEventEntity outboxEvent, DbContext dbContext)
{
    if (dbContext.Database.CurrentTransaction is null)
    {
        throw new InvalidOperationException(
            "Outbox events must be published within an active database transaction.");
    }

    dbContext.Set<OutboxEventEntity>().Add(outboxEvent);
}
```

This is the practical equivalent of a mandatory transaction propagation rule. A developer
who tries to stage an event after the transaction closed gets an exception in tests, not a
subtle data-loss bug in production.

## Duplicate transaction handling

Ledger uses `transaction_id` as the primary key. Two requests with the same ID cannot both
commit. On a unique violation, the service rolls back and returns:

```text
409 DUPLICATE_TRANSACTION
```

PostgreSQL surfaces `PostgresErrorCodes.UniqueViolation`; SQLite tests surface a UNIQUE
constraint message. The check supports both so offline integration tests exercise the same
branch.

The primary key is a backstop—the expected path is idempotency handling in ingestion. Layers
of protection let the platform fail safely when one layer is degraded.

## What the outbox relay does next

The ledger transaction does not talk to Kafka. A background worker in
[`OutboxRelay.cs`](../../../libs/Delta.Outbox/OutboxRelay.cs) later:

1. Claims unpublished rows (PostgreSQL uses `FOR UPDATE SKIP LOCKED`).
2. Publishes each event through the Kafka producer (`Acks=All`, idempotent producer).
3. Marks rows published only after delivery is acknowledged.

That relay is covered in depth in Series 2. For this article, the critical boundary is:
**the balance, entry, and outbox row commit in the same transaction; Kafka is a separate
step with at-least-once semantics.**

## Failure mode matrix

| Failure point | Database state | Event state | Recovery |
| :--- | :--- | :--- | :--- |
| Validation fails before transaction | Unchanged | None | Client fixes request |
| SaveChanges fails | Rolled back | None | Error returned; retry allowed |
| Commit succeeds, process crashes before response | Committed | Outbox row committed | Relay publishes event; client retries idempotently |
| Kafka down when relay runs | Committed | Row remains unpublished | Relay retries later |
| Duplicate transaction ID | Rolled back | None | `409 DUPLICATE_TRANSACTION` |
| Concurrent balance update | One rolls back | None | `409 OPTIMISTIC_LOCK_CONFLICT` |

## Testing persistence offline

EF Core tests use SQLite so they run without Docker:

- a SQLite in-memory connection is opened and passed to the test `DbContext`;
- `EnsureCreated` creates the model;
- the same service code runs with the same EF APIs.

Test coverage in
[`LedgerServiceTests.cs`](../../../tests/Delta.LedgerService.Tests/LedgerServiceTests.cs)
includes:

- two entries accumulate a balance,
- outbox row is staged with the ledger commit,
- duplicate transaction IDs return `409`,
- blank correlation/tenant fields fall back to ambient context,
- `Version` is configured as a concurrency token.

SQLite does not prove PostgreSQL locking behavior under contention; production verification
should include PostgreSQL integration tests when validating concurrency-heavy changes.

## Prove it

```bash
dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release
dotnet test tests/Delta.Outbox.Tests/Delta.Outbox.Tests.csproj -c Release
```

The outbox suite includes a test proving that publishing without an active transaction throws
and that a rolled-back transaction leaves no outbox row.

## Design-defense questions

1. Why is `transaction_id` also the ledger primary key if ingestion already deduplicates?
2. What does optimistic concurrency protect that a database transaction alone does not?
3. Why does the outbox publisher throw instead of warning when no transaction is active?
4. Is the outbox relay exactly-once or at-least-once? What do consumers need to assume?
5. What happens if the process crashes after `CommitAsync` but before the HTTP response?
6. Why do SQLite tests supplement rather than replace PostgreSQL tests for concurrency?

## Next reading

- [Series 0, Part 2 — Classic Controllers, Records & Problem Details](part-02-first-production-grade-api.md)
- [Series 2, Part 4 — The Transactional Outbox in .NET](../series-2-production-dotnet10-deep-dives/part-04-transactional-outbox-in-dotnet.md)
- [Architecture deep dive](../../architecture/architecture-deep-dive.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
