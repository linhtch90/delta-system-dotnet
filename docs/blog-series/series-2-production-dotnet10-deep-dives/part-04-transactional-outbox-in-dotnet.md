---
title: "The Transactional Outbox in .NET: SKIP LOCKED, At-Least-Once & Idempotent Consumers"
series: "series-2-production-dotnet10-deep-dives"
part: 4
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["outbox"]
prerequisites: ["series-0/part-04"]
code_refs: ["libs/Delta.Outbox/TransactionalOutboxPublisher.cs", "libs/Delta.Outbox/OutboxEventEntity.cs", "libs/Delta.Outbox/OutboxRelay.cs", "libs/Delta.Outbox/KafkaProducer.cs", "services/Delta.LedgerService/Services/LedgerCommandService.cs"]
tests: ["tests/Delta.Outbox.Tests/OutboxTests.cs", "tests/Delta.LedgerService.Tests/LedgerServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Outbox.Tests/Delta.Outbox.Tests.csproj -c Release"]
devto_tags: ["dotnet", "kafka", "architecture", "distributedsystems"]
---

# The Transactional Outbox in .NET: SKIP LOCKED, At-Least-Once & Idempotent Consumers

> A transactional outbox is a small table with a large responsibility: it is the bridge
> between an ACID database write and an at-least-once message broker. This deep dive covers
> how Delta stages, claims, publishes, and marks events, and what guarantees consumers must
> still provide.

## TL;DR

- Stage an outbox row in the same database transaction as the domain mutation.
- A relay worker polls unpublished rows and publishes them with Kafka acks-all and
  idempotent producer settings.
- PostgreSQL uses `FOR UPDATE SKIP LOCKED` so multiple relay pods can poll without locking
  each other on the same rows.
- Mark a row published only after the broker confirms delivery.
- The guarantee is at-least-once. Consumers must make effects idempotent.
- The relay is generic over the host `DbContext`, so each service registers it with its own
  schema.

## The outbox contract

In [`LedgerCommandService`](../../../services/Delta.LedgerService/Services/LedgerCommandService.cs),
the ledger commit and outbox insert happen inside one transaction:

```csharp
await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
// balance mutation + ledger entry + outbox entity
_outboxPublisher.Publish(outboxEvent, _dbContext);
await _dbContext.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`TransactionalOutboxPublisher` rejects the call if no transaction is active. That makes the
pattern enforceable in tests and review.

## Outbox entity and schema

[`OutboxEventEntity`](../../../libs/Delta.Outbox/OutboxEventEntity.cs) stores:

| Column | Purpose |
| :--- | :--- |
| `event_id` | Primary key (UUID string) |
| `aggregate_type` / `aggregate_id` | Domain reference and Kafka message key |
| `topic` | Destination topic (`delta.transactions.validated`) |
| `payload_json` | Serialized event body |
| `correlation_id`, `tenant_id` | Context for tracing and headers |
| `published`, `created_at`, `published_at` | Relay state and time ordering |
| Index `(published, created_at)` | Efficient unpublished claims |

The payload is produced once at stage time using the shared JSON options, ensuring the event
body is stable if the relay retries.

## Relay lifecycle

The relay has three parts:

1. [`OutboxRelayWorker`](../../../libs/Delta.Outbox/OutboxRelay.cs) — a `BackgroundService`
   driven by `PeriodicTimer`, creating a scope for each pass.
2. `OutboxRelayCoordinator<TContext>` — claims a batch, publishes each event, marks it
   published.
3. `KafkaDeltaMessageProducer` — a Confluent.Kafka producer configured for durability.

### Claiming rows

On PostgreSQL, the coordinator executes raw SQL inside a transaction:

```sql
SELECT event_id, aggregate_type, aggregate_id, topic, payload_json,
       correlation_id, tenant_id, published, created_at, published_at
FROM outbox_events
WHERE published = FALSE
ORDER BY created_at, event_id
LIMIT @batchSize
FOR UPDATE SKIP LOCKED
```

`SKIP LOCKED` prevents relay instances from blocking each other on the same rows. The
selection transaction commits once the batch is fetched. Publishing happens outside that
transaction so a slow broker does not hold database locks.

What does that mean for delivery? Two relay instances could potentially publish the same row
if timing overlaps or if a process crashes after publishing but before marking published.
That is expected: the outbox provides **at-least-once** delivery, not exactly-once.

For SQLite tests, the coordinator falls back to an EF query for unpublished rows and orders
the small result in memory, because SQLite cannot translate `ORDER BY` on `DateTimeOffset`.
The test verifies claim and mark-published behavior without requiring PostgreSQL.

### Publishing

[`KafkaDeltaMessageProducer`](../../../libs/Delta.Outbox/KafkaProducer.cs) configures:

- `Acks = Acks.All` — wait for broker acknowledgment from in-sync replicas,
- `EnableIdempotence = true` — prevent duplicate producer retries within the producer
  session,
- message key = aggregate ID (ordering per transaction),
- headers for correlation and tenant IDs.

The relay awaits `ProduceAsync` and checks `PersistenceStatus.NotPersisted`. Only after
success does it call `MarkPublishedAsync`, setting `published = true` and `published_at`.

If publishing throws, the row stays unpublished for a later poll. The worker logs the error
and continues on the next `PeriodicTimer` tick.

### Wiring per service

The extension is generic over the host context:

```csharp
builder.Services.AddDeltaOutbox<LedgerDbContext>(options =>
{
    options.RelaysEnabled = builder.Configuration.GetValue("Delta:Outbox:RelaysEnabled", false);
    options.BatchSize = builder.Configuration.GetValue("Delta:Outbox:BatchSize", 100);
});
```

The ledger host registers its context; the coordinator resolves `LedgerDbContext` from the
scope created by the worker. Tests use a dedicated `OutboxContext` to keep the same contract
under test.

## Options and tuning

| Option | Default | Consideration |
| :--- | :---: | :--- |
| `BatchSize` | 100 | Larger batches improve throughput but grow publish latency and memory |
| `PollInterval` | 250 ms | Lower adds database polling load; higher adds delivery delay |
| `RelaysEnabled` | true (configurable) | Keep disabled in offline/dev where Kafka is absent |
| `LockTimeout` | 30 s | Reserved for deployments using longer claim leases |

Polling is simple and predictable. At high event rates, tune batch size and poll interval
using measured evidence rather than guesses. When polling I/O on the OLTP primary becomes
the bottleneck, consider WAL-based change capture as a separate architectural step.

## Why not publish inside the business transaction?

You might be tempted to hold the transaction open while calling Kafka, then commit. That
reduces duplicates but couples database lock duration to broker latency and availability.
A Kafka slowdown would then exhaust connection pools and block unrelated ledger writes.

Delta chose the opposite: commit the outbox row quickly, then relay asynchronously. The cost
is duplicate delivery risk, which consumers must handle anyway for resilience to crashes.

## Consumer obligations

At-least-once delivery means consumers must tolerate duplicate events. Delta’s stream
processor uses idempotent sink patterns:

- ScyllaDB primary key includes `transaction_id`; inserts overwrite the same row.
- ClickHouse `JSONEachRow` inserts are batched; analytics queries are designed around event
  identity rather than unique row counts.
- Redis invalidation is idempotent.
- Poison messages go to a dead-letter path instead of blocking the partition.

## Failure modes

| Failure | Outbox state | Recovery |
| :--- | :--- | :--- |
| Kafka down during relay | Row unpublished | Next poll retries |
| Producer sends but ack lost | Row may remain unpublished | Duplicate publication; idempotent consumers absorb |
| Relay crashes after publish before mark | Row unpublished | Duplicate publication later |
| Database down during claim | No rows claimed | Worker logs and retries |
| Outbox row malformed | Publish may fail repeatedly | Alert and inspect; consider DLQ/quarantine |
| Relay disabled by config | Rows accumulate | Lag monitoring on unpublished count |

Operational metrics that matter: unpublished row count, oldest unpublished age, relay pass
failures, and publish latency.

## Prove it

```bash
dotnet test tests/Delta.Outbox.Tests/Delta.Outbox.Tests.csproj -c Release
dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release
```

Tests verify:

- publishing without an active transaction throws,
- rolling back a transaction removes the staged outbox row,
- relay claims only unpublished rows and the sink receives the event,
- ledger commits stage outbox rows in the same transaction.

The SQLite tests validate orchestration, not PostgreSQL lock contention. For production
changes to `SKIP LOCKED` behavior, run a PostgreSQL integration experiment and record it as
evidence.

## Design-defense questions

1. Why does Delta call the outbox guarantee “at-least-once” rather than “exactly-once”?
2. What happens if a relay crashes after Kafka acknowledges an event but before the row is
   marked published?
3. Why is publishing done outside the claim transaction? What trade-off does that create?
4. How does the in-memory tests’ `OutboxContext` exercise the generic relay registration?
5. What monitoring would you add to detect a stalled relay?
6. When would you switch from polling to change data capture, and what new risks appear?

## Next reading

- [Series 2, Part 3 — EF Core 10 in Production](part-03-ef-core-10-in-production.md)
- [Series 0, Part 5 — Redis for Payments](../series-0-building-production-dotnet10-service/part-05-redis-for-payments.md)
- [Series 1, Part 1 — Service Boundaries That Hold](../series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
