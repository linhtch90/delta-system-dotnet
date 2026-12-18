---
title: "Benchmarking Honestly: Open-Loop Load, Tail Latency & Coordinated Omission"
series: "series-3-reliability-performance-lab"
part: 1
level: "staff"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["benchmark-methodology"]
prerequisites: ["series-1/part-01"]
code_refs: ["tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "tests/load-test.sh", "tests/k6/delta-scale.js", "docs/blog-series/_templates/evidence-record.md"]
tests: ["tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["performance", "dotnet", "benchmarks", "testing"]
---

# Benchmarking Honestly: Open-Loop Load, Tail Latency & Coordinated Omission

> Performance numbers are easy to generate and easy to mislead. This article defines the
> measurement discipline used for Delta System: what to measure, how to avoid coordinated
> omission, why averages hide stalls, and what an evidence record must include before a claim
> can appear in an article.

## TL;DR

- Measure the **distribution**, not the average: p50 alone hides user pain.
- Closed-loop load generators wait for each request before sending the next; they under-report
  latency when the server stalls (coordinated omission).
- Use open-loop arrival rates or arrival-rate simulators when the question is user-perceived
  latency under steady traffic.
- Record environment, commit, SDK, warmup, duration, concurrency, and raw artifacts with
  every result.
- In-process benchmarks prove orchestration overhead; only an end-to-end stack proves
  network, storage, and operational behavior.

## Two questions, two experiments

Performance work goes wrong when “how fast is it?” replaces the actual question.

| Question | Suitable experiment |
| :--- | :--- |
| How much overhead does orchestration add per request in one process? | In-process harness with stubbed I/O |
| What latency do users see when requests arrive at a fixed rate? | Open-loop load generator against the running stack |
| Where does throughput saturate and what happens past the knee? | Stepped arrival rate up to and beyond saturation |
| Which component fails first under a dependency outage? | Chaos injection during steady load |

These experiments answer different questions. A single benchmark cannot answer all four.

## Why averages and closed loops lie

Suppose a request takes `6 ms` normally, but once per second a GC or lock stalls for
`400 ms` while the load generator waits for the previous response.

- The stopwatch records one `406 ms` request and many `6 ms` requests.
- Average latency looks acceptable.
- Percentile calculations over completed requests down-weight the stall because only one
  sample captured it.
- Meanwhile, real users arriving during the stall all waited behind it.

This is **coordinated omission**: the load generator coordinates its send time with the
server’s completion time, so it stops sending exactly when the server is slow. It hides the
tail users experience.

A closed-loop generator is still useful for measuring maximum sustainable throughput of a
concurrency-limited pool. It is a poor tool for measuring user latency under steady traffic.

## The Delta measurement strategy

Delta uses three layers, each with a clear scope.

### Layer 1 — In-process regression guardrails

[`HighLoadAndChaosTests`](../../../tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs)
contains an in-process benchmark that drives the ingestion use case with the real parallel
risk service, in-process idempotency, and a stub ledger.

What it proves:

- The orchestration path does not accidentally serialize work.
- Concurrent requests complete with bounded tail latency relative to the configured test
  threshold.
- Chaos scenarios such as a slow cache loader, risk outage, or rate-limiter failure do not
  violate invariants.

What it does **not** prove:

- Real HTTP, JSON serialization, network, database, or Kafka latency.
- Behavior under multi-pod scheduling or container CPU limits.
- Absolute production throughput.

The test asserts a regression ceiling (for example, `P99` below the configured microsecond
budget) and reports P50/P95/P99 plus throughput in the failure message. Run it to see the
current values in your environment:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

### Layer 2 — HTTP load against a running stack

[`tests/load-test.sh`](../../../tests/load-test.sh) provides a dependency-light smoke/load
driver using `curl`, and [`tests/k6/delta-scale.js`](../../../tests/k6/delta-scale.js)
provides a k6 scenario with threshold checks.

The k6 scenario defines failure and latency budgets:

- failed request rate below `1%`,
- P95 below `250 ms`,
- P99 below `500 ms`.

Those are guards for the test scenario, not universal claims about every deployment. They
depend on the environment, data size, external stores, and warmup. Adjust them for the
environment you are measuring and record the change.

### Layer 3 — Chaos and degradation experiments

A fast system that loses money or corrupts state under failure is not reliable. Chaos tests
in the same suite verify:

- risk outage releases locks and never reaches the ledger,
- slow dependency hits the deadline and returns manual review,
- Redis failure falls back locally instead of rejecting all traffic,
- poison stream messages are quarantined without stopping valid events,
- noisy tenants are limited while other tenants remain healthy.

These tests produce pass/fail guarantees, not throughput numbers.

## What a credible evidence record contains

Every performance claim in this blog series must link to an evidence record under
`docs/blog-series/evidence/`. Use the
[evidence record template](../../blog-series/_templates/evidence-record.md) and include:

| Field | Why it matters |
| :--- | :--- |
| Commit SHA | Code drift changes results |
| .NET SDK version | Runtime and JIT behavior change between versions |
| OS / kernel, CPU, memory | Tail latency is sensitive to scheduling and cores |
| Container runtime and limits | CPU throttling changes everything |
| Workload parameters | Arrival rate, duration, concurrency, payload shape |
| Warmup procedure | JIT, caches, connection pools need stabilization |
| Percentiles and failure counts | Aggregates hide customer impact |
| Raw artifacts | Reproducibility and follow-up analysis |

A result without these fields is an anecdote.

## Reading results without fooling yourself

When you look at a run:

1. **Check failures first.** A P99 of `20 ms` with 5% errors is a failed run, not a fast one.
2. **Check saturation.** Did throughput flatten while latency grew? That is the knee.
3. **Compare distributions.** A lower average with a higher P99 may be worse for users.
4. **Repeat runs.** Single runs are noisy; report variance or at least run three times.
5. **Separate warmup.** Cold JIT, empty caches, and new connections are a different workload.
6. **Record the negative result.** A benchmark that disproved an optimization is valuable.

## A minimal reproducible run

Start the local stack and run the HTTP load driver:

```bash
docker compose up -d
REQUESTS=5000 CONCURRENCY=64 ./tests/load-test.sh
```

For arrival-rate style load with k6 thresholds:

```bash
K6=true REQUESTS=10000 CONCURRENCY=64 ./tests/load-test.sh
```

For the in-process guardrails:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Then capture the output and environment in an evidence record before referencing the result
in an article.

## Common benchmarking mistakes

| Mistake | Consequence | Correction |
| :--- | :--- | :--- |
| Reporting only averages | Stalls invisible | Report P50/P95/P99 and failures |
| No warmup | JIT and pool startup skew results | Warm up, then measure |
| Closed loop with stalling server | Coordinated omission hides tail | Add open-loop or arrival-rate testing |
| Changing multiple variables per run | Cannot attribute effect | One change per experiment |
| Ignoring CPU throttling in containers | Latency jumps intermittently | Record limits and check throttling metrics |
| Citing numbers without environment | Unreproducible claims | Evidence record required |
| Optimizing a microbenchmark that never matters | Wasted complexity | Tie optimization to a user-visible budget |

## Design-defense questions

1. A service reports P99 `40 ms` in a closed-loop test but users complain about stalls.
   What measurement flaw should you investigate first?
2. Why can a throughput optimization reduce average latency while making P99 worse?
3. Which claims can an in-process benchmark support, and which require a full stack?
4. Why do we avoid throughput figures in article titles?
5. What would you record to make a failure-injection experiment reproducible by another
   engineer?
6. How do you decide the threshold for a CI performance gate without making CI flaky?

## Next reading

- [Series 2, Part 1 — AsyncLocal, DelegatingHandlers & Correlation](../series-2-production-dotnet10-deep-dives/part-01-asynclocal-correlation-request-context.md)
- [Developer guide: performance, load and chaos](../../developer-guide/06-performance-load-and-chaos-testing.md)
- [Series index](../series-3-reliability-performance-lab/README.md) · [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
