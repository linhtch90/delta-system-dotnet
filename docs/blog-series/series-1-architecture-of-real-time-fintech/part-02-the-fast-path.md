---
title: "The Fast Path: Risk Before Mutation, Idempotent Checkout & ACID Ledger"
series: "series-1-architecture-of-real-time-fintech"
part: 2
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["fast-path-design"]
prerequisites: ["series-1/part-01"]
code_refs: ["services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs", "services/Delta.RiskEngine/Services/ParallelRiskEvaluationService.cs", "services/Delta.LedgerService/Services/LedgerCommandService.cs", "libs/Delta.Cache/IdempotencyServices.cs", "libs/Delta.Outbox/TransactionalOutboxPublisher.cs"]
tests: ["tests/Delta.IngestionService.Tests/IngestionServiceTests.cs", "tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.RiskEngine.Tests/RiskEngineTests.cs"]
evidence_commands: ["dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release"]
devto_tags: ["architecture", "dotnet", "fintech", "distributedsystems"]
---

# The Fast Path: Risk Before Mutation, Idempotent Checkout & ACID Ledger

> Four invariants define the financial behavior of Delta System: no double charge, risk
> before mutation, atomic ledger plus event staging, and read isolation. This article traces
> those invariants through the synchronous checkout path and explains why each safeguard sits
> where it does.

## TL;DR

- Idempotency is enforced at ingestion with an owner-token lock and cached receipt.
- Risk evaluation runs before any ledger mutation and degrades to manual review, never
  approval, on timeout or dependency failure.
- The ledger commits balance change, ledger entry, and outbox row in one ACID transaction.
- Optimistic concurrency protects against lost updates; unique `transaction_id` protects
  against duplicate commits.
- The path is intentionally narrow; analytics and notifications happen asynchronously.

## The call graph

```text
Client
  │  POST /api/v1/transactions
  ▼
Edge Gateway ──► Ingestion ──► Risk Engine
                  │  │
                  │  └──────► Ledger ──► PostgreSQL (balance + entry + outbox)
                  │
                  └─────────► Redis (idempotency lock + cached receipt)
```

For a more detailed sequence, see
[data-flow-sequence.svg](../../architecture/data-flow-sequence.svg).

## Step 1: Idempotency state machine

[`IngestionOrchestrationUseCase`](../../../services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs)
calls the idempotency service before any business work.

State stored under `delta:idempotency:{key}`:

| Stored value | Meaning |
| :--- | :--- |
| absent | No prior request |
| lock token (random string) | Request in flight, TTL 30 seconds |
| `D{receipt json}` | Completed, TTL 24 hours |

Decision table:

| Lookup state | Action |
| :--- | :--- |
| Completed | Return cached receipt as replay (`200`) |
| InProgress | Return `409 DUPLICATE_IN_FLIGHT_REQUEST` |
| Missing → acquire succeeds | Execute fast path |
| Missing → acquire loses race | Return `409` |

The lock is released on any exception so a failed attempt does not poison the key for 30
seconds. Lua scripts ensure acquire/complete/release are atomic and owner-checked.

Why Redis and not PostgreSQL for this? Speed at the edge plus TTL semantics. Why is it not
the only protection? A Redis failover or lease expiry must never become a double charge;
the ledger’s unique transaction ID and optimistic concurrency are the authoritative backstop.

## Step 2: Risk decision under a deadline

[`ParallelRiskEvaluationService`](../../../services/Delta.RiskEngine/Services/ParallelRiskEvaluationService.cs)
evaluates three factors concurrently:

- **velocity** — local rolling amount per tenant/account,
- **tenant rules** — near-cache lookup of tenant tier and region policy,
- **anomaly heuristics** — missing device fingerprint, large amount, high-risk region.

Weighted combination: `0.35 * velocity + 0.35 * rules + 0.30 * anomaly`, capped at `1.0`.

Thresholds:

| Condition | Decision |
| :--- | :--- |
| `amount > 1,000,000` or score `>= 0.85` | `Rejected` |
| `amount > 50,000` or score `>= 0.55` | `ManualReviewRequired` |
| Otherwise | `Approved` |

A linked `CancellationTokenSource` enforces the deadline (default 50 ms). On timeout the
service returns `ManualReviewRequired` with `TIMEOUT_FALLBACK_QUEUE`; on a dependency error
it returns `ManualReviewRequired` with `DEGRADED_FALLBACK_QUEUE`.

The asymmetry is deliberate. A timeout cannot prove the transaction is safe, so the system
routes it to a human queue instead of failing open.

## Step 3: Decision mapping

The ingestion use case matches the sealed decision hierarchy:

| Decision | Action | HTTP response |
| :--- | :--- | :---: |
| `Approved` | Call ledger, cache receipt | `202` (`APPROVED_AND_COMMITTED`) |
| `ManualReviewRequired` | No ledger call; cache receipt | `202` (`QUEUED_FOR_MANUAL_REVIEW:{queue}`) |
| `Rejected` | Release lock; throw `DeltaBusinessException(422, ...)` | `422` problem |
| Replay of completed receipt | Return cached receipt | `200` (`idempotentReplay: true`) |

Manual review and rejection never mutate balances. That is the risk-before-mutation invariant.

A nuance: because a manual-review receipt is cached under the idempotency key, retrying the
same key returns the queued receipt rather than re-evaluating risk. A new decision requires a
new idempotency key, which is appropriate for a new checkout attempt.

## Step 4: The ACID ledger commit

For an approved decision, ingestion calls
[`LedgerCommandService.CommitTransactionAsync`](../../../services/Delta.LedgerService/Services/LedgerCommandService.cs)
with a generated `transaction_id` and the request context.

Inside one transaction:

1. Load or create the account balance row.
2. Apply the movement and increment the concurrency `version`.
3. Insert an immutable ledger entry.
4. Stage an outbox event through `TransactionalOutboxPublisher`.
5. `SaveChangesAsync` + `CommitAsync`.

Error mapping:

| Error | Result |
| :--- | :--- |
| Concurrent update lost version check | `409 OPTIMISTIC_LOCK_CONFLICT` |
| Duplicate `transaction_id` | `409 DUPLICATE_TRANSACTION` |
| Any other failure | Transaction rolls back; `500`/problem detail |

The outbox publisher throws if no transaction is active, making the atomicity requirement a
runtime check rather than a convention.

## Step 5: Receipt completion and replay

After the ledger returns the committed entry, ingestion builds the receipt and completes the
idempotency record with a 24-hour TTL. On replay:

- risk is not called again,
- the ledger is not called again,
- the stored JSON is deserialized and returned with `idempotentReplay = true`.

The receipt includes the transaction ID, tenant, account, amount, currency, status, risk
score, processing time, and processed timestamp.

## Failure analysis

### Scenario: crash after ledger commit, before idempotency completion

The ledger committed; ingestion crashed before storing `D{receipt}`. The Redis lock expires
after 30 seconds. A client retry with the same idempotency key then acquires a new lock and
calls risk and ledger again with—importantly—a newly generated transaction ID.

This is a known edge window. Production hardening options:

- derive `transaction_id` deterministically from `(tenantId, idempotencyKey)` so ledger’s
  unique key rejects a second commit,
- store idempotency state in the same database transaction (not possible across Redis and
  PostgreSQL without protocol changes),
- or use an outbox/transactional idempotency store.

The current implementation exposes this window rather than hiding it. Closing it requires
either a deterministic transaction ID derived from `(tenantId, idempotencyKey)` with ledger
deduplication on retry, or idempotency state stored transactionally in the same database.
This is a deliberate design discussion point: Redis gives speed and TTL, while PostgreSQL
owns the financial truth.

### Scenario: concurrent duplicate requests

Both requests call lookup; both see missing; both attempt atomic acquire. Exactly one wins.
The loser gets `409 DUPLICATE_IN_FLIGHT_REQUEST`. The winner completes or releases on error.

### Scenario: risk timeout

The linked deadline cancels parallel work; risk returns manual review; no ledger call occurs;
ingestion caches the queued receipt and returns `202`.

### Scenario: manual review queue unreachable

Manual review is represented in the receipt, not in a synchronous queue call. Downstream
processing of manual-review receipts is a separate asynchronous concern; this keeps checkout
bounded if a queue is slow.

## Why the fast path is narrow

Every synchronous dependency adds latency and failure probability. The design keeps the
checkout path to:

1. Redis idempotency operations,
2. risk evaluation,
3. one ledger transaction.

No Kafka publish, no analytics write, no email, no settlement in the request. Those happen
asynchronously. That narrowness is what allows the write path to be reason about and tested.

## Prove it

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
dotnet test tests/Delta.RiskEngine.Tests/Delta.RiskEngine.Tests.csproj -c Release
dotnet test tests/Delta.LedgerService.Tests/Delta.LedgerService.Tests.csproj -c Release
```

Tests cover accepted/review/rejected decisions, replay and in-flight conflict, risk deadline
fallback, ledger accumulation and duplicate rejection, and outbox staging in the same
transaction.

## Design-defense questions

1. Why is idempotency stored in Redis if ledger also enforces unique transaction IDs?
2. What is the failure window if ingestion crashes between ledger commit and receipt cache?
3. Why does manual review cache the receipt rather than re-evaluating on retry?
4. Why does risk degrade to manual review instead of returning an error or approving?
5. Where would you add a synchronous notification call, and what would you give up?
6. How would you close the crash-after-commit window with a deterministic transaction ID?

## Next reading

- [Series 1, Part 1 — Service Boundaries That Hold](part-01-service-boundaries-that-hold.md)
- [Series 0, Part 1 — Tracing One $50 Payment End to End](../series-0-building-production-dotnet10-service/part-01-from-monolith-to-services.md)
- [Series 2, Part 2 — Resilience in .NET with Polly v8](../series-2-production-dotnet10-deep-dives/part-02-resilience-with-polly-v8.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
