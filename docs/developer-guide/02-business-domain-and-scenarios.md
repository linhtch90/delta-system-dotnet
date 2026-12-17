# 02 — Business Domain, Financial Invariants & Real-World Scenarios

To maintain or extend **Delta System**, understand **why** the rules exist, not just how the
code compiles. This guide explains the business domain, terminology, non-negotiable
invariants, and five real-world journeys traced through the services.

---

## 1. The Business Model

**Delta System** is a multi-tenant B2B2C real-time transaction processing, fraud prevention,
and financial telemetry platform—the same shape as Stripe, Adyen, or Braintree:

1. **Tenants (merchants / partners)** identify themselves with `X-Tenant-Id`. Rate limits,
   cache keys, risk rules, and analytics are isolated per tenant.
2. **End customers (`accountId`) and counterparties (`counterpartyId`)** are the payer and
   payee of a financial movement.
3. **Risk and compliance officers** configure policies, monitor P99 risk scores, and review
   flagged transactions.
4. **Finance and analytics teams** consume summaries and time-series telemetry from the
   Query API.

---

## 2. Domain Glossary

| Business Term | Code Representation | Meaning |
| :--- | :--- | :--- |
| **Tenant** | `tenantId` (`X-Tenant-Id`) | Partner organization; strict isolation boundary |
| **Idempotency Key** | `idempotencyKey` (`Idempotency-Key`) | Client-generated key guaranteeing at-most-once execution |
| **Correlation ID** | `correlationId` (`X-Correlation-Id`) | Trace identifier propagated across services, logs, and events |
| **Transaction Command** | `TransactionCommand` | Request to move funds between accounts in a region |
| **Velocity** | `EvaluateAccountVelocityAsync` | Rolling account spend; spikes indicate compromise |
| **Risk Decision** | `RiskDecision` | Sealed record hierarchy: `Approved`, `Rejected`, `ManualReviewRequired` |
| **Ledger Entry** | `LedgerEntryEntity` | Immutable accounting record; corrections are new entries |
| **Transactional Outbox** | `OutboxEventEntity` | Staging row written in the same transaction as the ledger entry |
| **Dead Letter Queue** | `delta.dlq`, `delta.batch.dlq` | Quarantine topics for poison-pill events or batch rows |
| **Near Cache** | `TwoTierNearCache` | L1 `IMemoryCache` + L2 Redis with invalidation and single-flight |
| **Batch Job** | `BatchJobExecutionEntity` | Run metadata for Quartz-scheduled or on-demand jobs |

---

## 3. The Four Non-Negotiable Invariants

> **Invariant 1 — Zero Double-Charging (Strict Idempotency)**
> The same `(tenantId, idempotencyKey)` executes the ledger mutation at most once and
> returns the original receipt with `idempotentReplay = true`.

> **Invariant 2 — Risk Before Mutation**
> No transaction touches `Delta.LedgerService` unless `Delta.RiskEngine` returned
> `RiskDecision.Approved`. Both `Rejected` and `ManualReviewRequired` never mutate balances.

> **Invariant 3 — Atomic Ledger + Event Emission (Zero Dual-Write)**
> Every committed ledger entry has a matching outbox event written in the exact same ACID
> transaction. `TransactionalOutboxPublisher` throws if there is no active database
> transaction. Never publish to Kafka directly inside a business transaction.

> **Invariant 4 — Read Queries Never Degrade Live Checkouts**
> Analytics endpoints are served by `Delta.QueryService` from ClickHouse/ScyllaDB and the
> two-tier cache—never from heavy aggregations against live PostgreSQL ledger tables.

---

## 4. Five Traced Scenarios

### Scenario 1 — Happy-Path Mobile Checkout (`<15ms` fast lane)

Alice pays `$120.50` on Merchant Acme's app using a verified device.

1. **Edge Gateway** (`EdgeGatewayController`): consumes a rate-limit token for the tenant
   and forwards the request.
2. **Ingestion** (`IngestionOrchestrationUseCase`): acquires the idempotency lock and
   calls `IRiskEngineClient`.
3. **Risk** (`ParallelRiskEvaluationService`): evaluates velocity, tenant rules, and
   anomaly heuristics in parallel with a linked deadline:
   - velocity → low
   - tenant rule cache → `STANDARD_TIER`, region `US-EAST` → `0.05`
   - anomaly heuristic with device fingerprint and small amount → `0.02`
   - combined score `< 0.55` → `RiskDecision.Approved(…, "FAST_LANE", …)`
4. **Ledger** (`LedgerCommandService`): in one transaction updates the balance, inserts the
   entry, and stages an outbox event.
5. **Response**: `HTTP 202 Accepted` with receipt `APPROVED_AND_COMMITTED`.

### Scenario 2 — Network Blip (Idempotent Retry)

Alice's phone retries after losing connectivity.

1. Ingestion looks up the idempotency key; `DistributedIdempotencyService` finds the
   completed JSON receipt.
2. It returns `HTTP 200` with `idempotentReplay = true` in under a millisecond—without
   re-running risk or charging again.

If a second request arrives while the first is in flight, Ingestion returns `HTTP 409`
`DUPLICATE_IN_FLIGHT_REQUEST`.

### Scenario 3 — High-Value Corporate Wire (`$75,000`) Held for Review

1. Risk detects `amount > 50,000` (or score `>= 0.55`).
2. It returns `ManualReviewRequired(score, "TIER_2_COMPLIANCE_QUEUE", …)`.
3. Ingestion matches the decision, **skips** the ledger call, and returns
   `QUEUED_FOR_MANUAL_REVIEW:TIER_2_COMPLIANCE_QUEUE`, caching the receipt under the key.

### Scenario 4 — Stolen-Card Fraud (`HTTP 422`)

1. Risk computes a combined score `>= 0.85` or amount exceeds the hard limit and returns
   `Rejected(..., "HIGH_RISK_THRESHOLD_EXCEEDED", …)`.
2. Ingestion throws `DeltaBusinessException(422, "RISK_REJECTED_HIGH_RISK_THRESHOLD_EXCEEDED", …)`.
3. The exception handler returns an RFC 9457 `application/problem+json` response with
   context fields.

### Scenario 5 — Analytics During a Flash Sale

1. The outbox relay claims unpublished rows with `FOR UPDATE SKIP LOCKED` and publishes
   them to Kafka topic `delta.transactions.validated` with acks-all and idempotence.
2. `ValidatedTransactionStreamProcessor` slices the stream into micro-batches with
   `Chunk(100)` and fans out with `Task.WhenAll` under a 5s deadline to:
   - ScyllaDB (`UNLOGGED BATCH` by `(tenant_id, bucket_day)`),
   - ClickHouse (`JSONEachRow` into a `MergeTree` table),
   - Redis near-cache invalidation across pods.
3. `Delta.QueryService` serves `GET /api/v1/analytics/tenants/{tenantId}/summary` from
   ClickHouse (or the deterministic fallback projection) through the two-tier near cache so
   repeated dashboard refreshes are served from L1/L2.

---

## 5. Decision Thresholds (Parity Reference)

| Rule | Value |
| :--- | :--- |
| Hard rejection amount | `> 1,000,000.00` |
| Manual-review amount | `> 50,000.00` |
| Anomaly amount heuristic | `> 25,000.00` |
| Velocity limit | `500,000.00` |
| Approve / manual / reject score | `< 0.55` / `0.55–0.85` / `≥ 0.85` |
| Batch single-item cap | `5,000,000.00` |
| Batch risk threshold | `≥ 0.85` rejected |
| Rate-limit burst capacity | `5000` per tenant per second window |

Continue with [03 — .NET 10 Codebase Tour](03-dotnet10-codebase-tour.md).
