---
title: "Chaos Engineering in .NET: Dependency Outages, Deadlines, Redis Blackouts & Poison Pills"
series: "series-3-reliability-performance-lab"
part: 3
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["chaos-engineering"]
prerequisites: ["series-3/part-02"]
code_refs: ["tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs", "services/Delta.RiskEngine/Services/ParallelRiskEvaluationService.cs", "services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs", "services/Delta.StreamProcessor/Processing/ValidatedTransactionStreamProcessor.cs"]
tests: ["tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["chaosengineering", "dotnet", "resilience", "testing"]
---

# Chaos Engineering in .NET: Dependency Outages, Deadlines, Redis Blackouts & Poison Pills

> Chaos engineering is not random destruction. It is hypothesis-driven failure injection
> with clear expected behavior. This article walks through the deterministic chaos suite in
> Delta System and how to extend the same thinking to real infrastructure.

## TL;DR

- State a hypothesis before injecting a fault: what must remain true, and what is allowed
  to degrade?
- Inject failures at interface boundaries with substitutes to keep tests fast and repeatable.
- Verify invariants, not just HTTP codes: locks released, no ledger mutation on rejection,
  poison pills isolated.
- Use linked deadlines so slow dependencies degrade into known business fallbacks.
- When testing real infrastructure, control blast radius and record evidence.

## Hypothesis-driven failure testing

For each experiment, define:

1. **Steady state:** the behavior that must hold under normal conditions.
2. **Fault:** what is broken and for how long.
3. **Expected degradation:** what may change but must remain safe.
4. **Abort condition:** when to stop and revert.

Delta’s in-process chaos suite tests four scenarios that map to real production risks.

## Scenario 1 — Risk engine outage

**Hypothesis:** If risk evaluation fails, requests fail without charging the customer, and
the idempotency lock is released so a later retry can proceed.

Test:
`Chaos1_RiskOutageFailsAndReleasesIdempotencyLock`.

Setup:

- substitute `IRiskEngineClient` that always throws `HttpRequestException`,
- real `IngestionOrchestrationUseCase` with in-process idempotency and stub ledger,
- send 50 requests with distinct idempotency keys.

Expected behavior:

- each request throws,
- the ledger client is never called,
- the first idempotency key is `Missing` after the failure (lock was released).

Why release matters: if the lock were left behind, retries for 30 seconds would get `409`
even though the first attempt never touched the ledger.

Production nuance: risk evaluation POST calls are not retried by the HTTP pipeline; an
outage surfaces as an error or, for the risk service internally, a manual-review fallback
when its own cache dependency fails.

## Scenario 2 — Slow dependency deadline

**Hypothesis:** When a risk dependency exceeds the evaluation deadline, the service returns
`ManualReviewRequired` with `TIMEOUT_FALLBACK_QUEUE` before the slow dependency completes,
and never approves.

Test: `Chaos2_SlowRiskCacheLoaderIsInterruptedByDeadline`.

Setup:

- substitute near cache whose loader delays 400 ms and respects the token,
- risk service deadline set to 25 ms.

Expected behavior:

- decision is `ManualReviewRequired`,
- queue is `TIMEOUT_FALLBACK_QUEUE`,
- elapsed time is far below 400 ms.

This proves the deadline is enforced by cancellation, not by waiting for the dependency.

## Scenario 3 — Redis blackout for rate limiting

**Hypothesis:** If the distributed KV fails, the gateway limiter degrades to local
in-memory accounting instead of rejecting every request.

Test: `Chaos3_LocalRedisOutageDegradesToInMemoryFallback`.

Setup:

- substitute `IDistributedKV` whose `EvaluateFixedWindowAsync` throws,
- limiter with capacity 5 and system time.

Expected behavior:

- first request is allowed,
- remaining tokens returned from local fallback (`4`).

Production nuance: local fallback enforces per-pod limits rather than global tenant quota.
It preserves availability but weakens fairness; operators should alert on fallback events.

## Scenario 4 — Poison-pill flood in stream processing

**Hypothesis:** Malformed events are isolated and valid events continue processing, even in a
large mixed batch.

Test: `Chaos4_FloodWithPoisonPillsProcessesAllValidAndQuarantinesPoisons`.

Setup:

- 5,000 valid `ValidatedTransactionEvent` payloads,
- 25 malformed payloads interleaved,
- micro-batch size 100,
- offline sink (local counters/buffers).

Expected behavior:

- 5,000 events processed,
- ClickHouse local count equals 5,000,
- DLQ buffer contains 25 entries.

Why it matters: a Kafka consumer that throws on the first bad message and never advances
offsets creates a stuck partition. The processor separates poison from valid events.

## Additional deterministic check — noisy neighbor

`Backpressure_NoisyNeighborThrottledWithoutAffectingVipTenant` verifies rate-limit isolation:
250 attacker requests with capacity 100 produce 100 allowed and 150 `429`s; 100 VIP requests
all succeed. See the backpressure article for details.

## Why inject at interfaces rather than real dependencies in CI

Deterministic tests need:

- no Docker requirement,
- millisecond execution,
- exact control over failure timing,
- repeatable assertions.

Interface substitution provides all four. It proves the application’s handling logic under
that failure mode. It does **not** prove network behavior, broker disconnects, or database
locks.

Use a layered strategy:

| Layer | Tooling | Proves |
| :--- | :--- | :--- |
| Unit/chaos suite | Substitutes, fake time | Invariants and degradation paths |
| Integration (compose) | Stop/restart containers, network controls, k6 | Wire behavior, timeouts, recovery |
| Staging/production | Controlled experiments, feature flags | Realistic failure behavior |

## Extending to infrastructure chaos (without breaking prod)

If you run live chaos experiments:

1. Start in a staging namespace with production-like config.
2. Inject one fault at a time (kill Redis pod, add latency to risk service, pause Kafka).
3. Record start/end time, commit, environment, and observable signals in an evidence record.
4. Define a blast radius: one tenant or one synthetic canary key.
5. Keep rollback immediate and known.
6. Never test in production without explicit approval and a stop condition.

Useful experiment ideas for Delta:

- kill Redis during checkout load; observe local fallback and latency increase,
- add 500 ms latency to risk service; verify manual-review fallback and trace deadline,
- stop Kafka; watch outbox rows accumulate and drain after restart,
- kill ClickHouse; verify query fallback and sink degradation,
- fill a stream consumer group lag; verify autoscaling and offset behavior.

## Observing chaos experiments

During experiments track:

- error rate and status distribution (`409`, `429`, `500`, `502`, `503`, `504`),
- idempotency lock state / replay behavior,
- unpublished outbox count and oldest age,
- consumer lag and DLQ rate,
- circuit breaker state and timeout counters,
- resource saturation (CPU, memory, thread pool, GC).

The OpenTelemetry signals should explain *why* each status occurred, not just that it did.

## Failure analysis

| Chaotic condition | Correct degraded behavior | Common wrong behavior |
| :--- | :--- | :--- |
| Risk outage | Error or manual review; no ledger mutation | Auto-approve to keep checkout “up” |
| Slow risk dependency | Deadline fallback | Request hangs until proxy timeout |
| Redis down | Local fallback or explicit error | All requests fail with opaque `500` |
| Kafka down | Outbox rows stay unpublished; retries later | Ledger commit fails or events are lost |
| Poison message | DLQ isolation; valid messages continue | Partition offset stuck forever |
| Analytics store down | Cached/empty/fallback response | Checkout blocked by dashboard dependency |

## Prove it

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

All scenarios described here are automated assertions in
[`HighLoadAndChaosTests.cs`](../../../tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs).
Read the test bodies to see exact expected values and the setup used for each substitute.

## Design-defense questions

1. Why does a timeout in risk evaluation return manual review rather than an error or
   approval?
2. What invariant would break if ingestion did not release the idempotency lock on failure?
3. How does local rate-limit fallback change the tenant fairness model?
4. Why is poison-pill isolation required for at-least-once consumers?
5. Which chaos experiments require real infrastructure to be meaningful, and why?
6. What is your rollback and blast-radius plan for a live chaos experiment?

## Next reading

- [Series 3, Part 2 — Backpressure and Noisy Neighbors](part-02-backpressure-and-noisy-neighbors.md)
- [Series 0, Part 1 — Tracing One $50 Payment End to End](../series-0-building-production-dotnet10-service/part-01-from-monolith-to-services.md)
- [Performance and chaos guide](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
