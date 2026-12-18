# Delta System — Master Study Guide

This guide turns the blog series into a structured learning path for engineers targeting
senior, staff, or principal roles in backend, distributed systems, or platform engineering.

Use it together with the [Editorial Roadmap](00-editorial-roadmap.md) and the
[Glossary](glossary.md).

---

## 1. How to Study

Use a four-step loop for each topic:

1. **Read** the article and its diagram without copying code.
2. **Trace** the linked implementation and tests in the repository.
3. **Prove** the behavior by running the verification command; optionally break a safeguard
   and watch a test fail.
4. **Defend** the design by answering the design-defense questions without notes.

Passive reading builds familiarity. Running experiments and defending trade-offs builds
engineering judgment.

---

## 2. Placement diagnostic

| Current experience | Start at | Goal |
| :--- | :--- | :--- |
| New to ASP.NET Core or distributed services | Series 0 (A1–A7) | Build clean services and understand the transaction flow end to end |
| Mid-level .NET engineer (2–5 years) | Series 1 (B1–B5) + selected Series 2 | Understand system boundaries, consistency, and operational design |
| Senior engineer preparing for architecture interviews | Series 1 + Series 2 + Series 3 (D1–D3, D6) | Defend latency, reliability, and scaling decisions with evidence |
| Staff or principal engineer | Series 3 + Series 4, plus capacity math via Series 2 | Lead measurement, failure analysis, and platform standards |

---

## 3. Learning paths

### Track A — Foundations (beginner → intermediate)

- [A1 — From Monolith to Services: Tracing One $50 Payment End to End](series-0-building-production-dotnet10-service/part-01-from-monolith-to-services.md)
- [A2 — Your First Production-Grade .NET 10 API](series-0-building-production-dotnet10-service/part-02-first-production-grade-api.md)
- [A3 — Calling Downstream Services Safely](series-0-building-production-dotnet10-service/part-03-calling-downstream-services-safely.md)
- [A4 — Persistence Without Surprises](series-0-building-production-dotnet10-service/part-04-persistence-and-outbox.md)
- [A5 — Redis for Payments](series-0-building-production-dotnet10-service/part-05-redis-for-payments.md)
- [A6 — Events in Motion](series-0-building-production-dotnet10-service/part-06-kafka-workers-and-quartz-jobs.md)
- [A7 — Run and Test the Whole Stack Locally Without Docker](series-0-building-production-dotnet10-service/part-07-run-and-test-locally.md)

Companion references:
[Onboarding guide](../developer-guide/01-onboarding-and-quickstart.md) ·
[Business domain and scenarios](../developer-guide/02-business-domain-and-scenarios.md)

### Track B — System Architecture (mid-level → senior)

- [B1 — Service Boundaries That Hold: CQRS, Data Ownership & Polyglot Persistence](series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)
- [B2 — The Fast Path](series-1-architecture-of-real-time-fintech/part-02-the-fast-path.md)
- [B3 — Eventual Consistency by Design](series-1-architecture-of-real-time-fintech/part-03-eventual-consistency-by-design.md)
- [B4 — Batch at Scale with Quartz.NET 4](series-1-architecture-of-real-time-fintech/part-04-batch-at-scale-with-quartz.md)
- [B5 — Day-2 Operations](series-1-architecture-of-real-time-fintech/part-05-day-2-operations.md)

Companion references:
[System design guide](../developer-guide/05-system-design-architecture-and-adrs.md) ·
[Architecture deep dive](../architecture/architecture-deep-dive.md) ·
[ADRs](../adr/0001-dotnet10-architecture-and-platform-mapping.md)

### Track C — .NET 10 Implementation (senior)

- [C1 — AsyncLocal, DelegatingHandlers & Correlation: Request Context Done Right](series-2-production-dotnet10-deep-dives/part-01-asynclocal-correlation-request-context.md)
- [C2 — Resilience in .NET with Polly v8](series-2-production-dotnet10-deep-dives/part-02-resilience-with-polly-v8.md)
- [C3 — EF Core 10 in Production](series-2-production-dotnet10-deep-dives/part-03-ef-core-10-in-production.md)
- [C4 — The Transactional Outbox in .NET](series-2-production-dotnet10-deep-dives/part-04-transactional-outbox-in-dotnet.md)
- [C5 — Two-Tier Near Cache Internals](series-2-production-dotnet10-deep-dives/part-05-two-tier-near-cache-internals.md)
- [C6 — Stream Processing in .NET](series-2-production-dotnet10-deep-dives/part-06-stream-processing-in-dotnet.md)
- [C7 — OpenTelemetry for .NET 10](series-2-production-dotnet10-deep-dives/part-07-opentelemetry-for-dotnet-10.md)

Companion references:
[Codebase tour](../developer-guide/03-dotnet10-codebase-tour.md) ·
[Extending and maintaining](../developer-guide/04-extending-and-maintaining-guide.md)

### Track D — Reliability & Performance (senior → staff)

- [D1 — Benchmarking Honestly: Open-Loop Load, Tail Latency & Coordinated Omission](series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)
- [D2 — Backpressure and Noisy Neighbors](series-3-reliability-performance-lab/part-02-backpressure-and-noisy-neighbors.md)
- [D3 — Chaos Engineering in .NET](series-3-reliability-performance-lab/part-03-chaos-engineering-in-dotnet.md)
- [D4 — Profiling .NET 10](series-3-reliability-performance-lab/part-04-profiling-dotnet-10.md)
- [D5 — Database & Batch Performance Physics](series-3-reliability-performance-lab/part-05-database-and-batch-performance-physics.md)
- [D6 — Capacity Math for .NET Systems](series-3-reliability-performance-lab/part-06-capacity-math-for-dotnet-systems.md)

Companion references:
[Performance, load and chaos testing](../developer-guide/06-performance-load-and-chaos-testing.md) ·
[Batch processing](../developer-guide/07-high-performance-batch-processing.md)

### Track E — Engineering Practice (lead / staff)

- [E1 — The Zero-Docker Test Pyramid for Distributed .NET Systems](series-4-engineering-practice-ai-native/part-01-zero-docker-test-pyramid.md)
- [E2 — Build Guardrails and Supply Chain](series-4-engineering-practice-ai-native/part-02-build-guardrails-and-supply-chain.md)
- [E3 — AI-Assisted Engineering That Ships](series-4-engineering-practice-ai-native/part-03-ai-assisted-engineering-that-ships.md)

Companion references:
[AGENTS.md](../../AGENTS.md) ·
[Implementation plan](../implementation_plan.md)

---

## 4. Hands-on labs (with the launch set)

### Lab 1 — Follow one transaction through every hop

Run the ingestion integration tests and trace the approved path from `RequestContext`
through risk and ledger.

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

Observe:

- Idempotency lookup/acquire/complete/release order.
- Risk decision mapping to ledger or manual review.
- `202` for new accepted work and `200` for idempotent replay.

### Lab 2 — Break a correlation header and find the gap

Inspect `CorrelationMiddleware` and `CorrelationPropagationHandler`, then create a focused
test proving that an inbound `X-Correlation-Id` is echoed on the response and reused on
outbound calls. Run:

```bash
dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release
```

### Lab 3 — Measure tail latency with the in-process benchmark

Run the load/chaos suite and inspect the percentile assertions and chaos scenarios:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Record the observed output in an evidence record using
[_templates/evidence-record.md](_templates/evidence-record.md). Do not cite a number without
recording the environment and command.

### Lab 4 — Inspect the batch partition model

Trace deterministic bucketing, keyset pagination, checkpoints, and dead-letter isolation in
`Delta.BatchProcessor`:

```bash
dotnet test tests/Delta.BatchProcessor.Tests/Delta.BatchProcessor.Tests.csproj -c Release
```

---

## 5. Design-defense questions

Use these to test understanding of the launch material. Later series add deeper questions.

1. A mobile client times out after the ledger commits but before ingestion caches the
   receipt. What happens when it retries with the same `Idempotency-Key`? Which component
   enforces the financial invariant if ingestion is unavailable?
2. What does the transactional outbox guarantee: at-most-once, at-least-once, or
   exactly-once delivery? What must consumers do to make duplicates harmless?
3. Why does the query service never compute live analytics from the ledger database? What
   breaks first if it does under a flash sale?
4. Why are retries disabled for money-mutating HTTP calls while the resilience pipeline
   still enables circuit breakers and concurrency limits?
5. What happens to `AsyncLocal` request context when work is launched with `Task.Run` or a
   background hosted service? Where must context be created explicitly?
6. Why is `X-Correlation-Id` echoed on response headers even when the caller supplies it?
7. Why must the outbox publisher refuse to operate without an active database transaction?
8. Why are volatile throughput numbers kept out of article titles and paired with evidence
   records instead?

---

## 6. Capstone checklist

A reader is ready for senior-level follow-up when they can:

- [ ] Trace a transaction from edge gateway to analytics sink using diagrams and source code.
- [ ] Explain the four invariants (idempotency, risk before mutation, atomic ledger+outbox,
      read isolation) and name the code that protects each.
- [ ] Run the offline test suite and explain what each test project proves.
- [ ] Produce an evidence record for one benchmark with reproducible commands.
- [ ] State what a benchmark does not prove and identify the next experiment.
