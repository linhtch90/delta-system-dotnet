---
title: "Resilience in .NET with Polly v8: Timeouts, Circuit Breakers & Bulkheads"
series: "series-2-production-dotnet10-deep-dives"
part: 2
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["resilience"]
prerequisites: ["series-0/part-03"]
code_refs: ["libs/Delta.Observability/DeltaResilienceExtensions.cs", "libs/Delta.Observability/DeltaProblemDetailsExceptionHandler.cs", "services/Delta.IngestionService/Program.cs", "services/Delta.EdgeGateway/Program.cs"]
tests: ["tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "tests/Delta.EdgeGateway.Tests/EdgeGatewayTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["dotnet", "resilience", "polly", "microservices"]
---

# Resilience in .NET with Polly v8: Timeouts, Circuit Breakers & Bulkheads

> Resilience is not “add retries.” It is a set of bounded behaviors that protect a caller,
> a callee, and shared resources under failure. This deep dive covers the standard resilience
> pipeline used in Delta System and why mutation endpoints are treated differently.

## TL;DR

- Use `Microsoft.Extensions.Http.Resilience` (Polly v8) to configure one consistent pipeline
  for typed HTTP clients.
- Set attempt and total timeouts so a slow dependency cannot pin work indefinitely.
- Use a circuit breaker to stop hammering a failing dependency and fail fast.
- Use a concurrency limiter as a bulkhead so one dependency cannot consume all outbound
  capacity.
- Retry only idempotent operations; for money mutations, disable retries with a `ShouldHandle`
  predicate.
- Map circuit-open, timeout, and limiter rejections to distinct RFC 9457 problem responses.

## The problem

A naive HTTP call with no policy has two failure modes:

1. **Slow dependency:** the caller waits until default timeout or forever, consuming tasks,
   memory, and request slots.
2. **Failing dependency:** every request tries again immediately, amplifying load and
   making recovery slower.

Adding naive retries helps transient blips but introduces new risks:

- retrying a ledger commit can double-charge if the server committed before the connection
  failed,
- retrying a timeout can multiply load on a struggling dependency,
- unbounded concurrency can let one slow dependency starve all traffic.

Resilience is about choosing failure behavior deliberately.

## The pipeline

[`DeltaResilienceExtensions.AddDeltaResilience`](../../../libs/Delta.Observability/DeltaResilienceExtensions.cs)
wraps the standard resilience handler with Delta defaults:

```csharp
builder.AddStandardResilienceHandler(standard =>
{
    if (settings.EnableRetry)
    {
        standard.Retry.MaxRetryAttempts = settings.MaxRetryAttempts;
        standard.Retry.Delay = TimeSpan.FromMilliseconds(100);
        standard.Retry.UseJitter = true;
    }
    else
    {
        standard.Retry.MaxRetryAttempts = 1;
        standard.Retry.ShouldHandle = _ => PredicateResult.False();
    }

    standard.AttemptTimeout.Timeout = settings.AttemptTimeout;
    standard.TotalRequestTimeout.Timeout = settings.TotalRequestTimeout;
    standard.CircuitBreaker.FailureRatio = settings.CircuitBreakerFailureRatio;
    standard.CircuitBreaker.MinimumThroughput = settings.CircuitBreakerMinimumThroughput;
    standard.CircuitBreaker.SamplingDuration = settings.CircuitBreakerSamplingDuration;
    standard.RateLimiter.DefaultRateLimiterOptions.PermitLimit = settings.ConcurrencyLimit;
    standard.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
    ...
});

builder.AddHttpMessageHandler<CorrelationPropagationHandler>();
```

Defaults in `DeltaHttpResilienceOptions`:

| Setting | Default | Purpose |
| :--- | :--- | :--- |
| Attempt timeout | 750 ms | Bound a single attempt |
| Total request timeout | 2 s | Bound the entire operation including retries |
| Circuit failure ratio | 0.5 | Open when half of sampled calls fail |
| Minimum throughput | 5 | Avoid opening on tiny sample noise |
| Sampling duration | 10 s | Window for failure-ratio calculation |
| Concurrency limit | 500 | Bulkhead per client pipeline |
| Retry | Disabled unless opted in | Protect mutations |

Exact values are configuration choices; the important part is that every bound is explicit.

## Why mutation retries are disabled

Consider the ledger commit:

1. Ingestion sends `POST /api/v1/ledger/entries`.
2. Ledger commits the transaction.
3. The response is lost before ingestion receives it.
4. If ingestion retried, the ledger would see either:
   - a duplicate transaction ID and return `409`, or
   - if transaction IDs were generated per retry, a second debit.

Delta avoids relying on luck:

- Ingestion generates the transaction ID once per logical attempt and passes it in the
  request.
- Ledger enforces a primary key on `transaction_id` and returns `409 DUPLICATE_TRANSACTION`
  on collision.
- The HTTP client disables retries for ledger calls.

The unique key is a safety net for edge cases; disabling retries removes the common trigger.

## Circuit breaker behavior

A circuit breaker has three states:

- **Closed:** calls flow; failures are sampled over the sampling duration.
- **Open:** calls are rejected immediately without touching the dependency.
- **Half-open:** a limited probe is allowed to test recovery.

When the circuit is open, the HTTP pipeline throws `BrokenCircuitException`, which
[`DeltaProblemDetailsExceptionHandler`](../../../libs/Delta.Observability/DeltaProblemDetailsExceptionHandler.cs)
maps to:

```json
{
  "title": "CIRCUIT_BREAKER_OPEN",
  "status": 503,
  "detail": "Downstream circuit breaker is open; retry shortly.",
  "errorCode": "CIRCUIT_BREAKER_OPEN"
}
```

This is useful at the gateway: clients get a fast `503` instead of waiting on timeouts.

## Timeouts and deadlines

There are two timeout levels:

- **Attempt timeout:** bounds one HTTP attempt. If retry is enabled, each attempt has its own
  budget.
- **Total request timeout:** bounds the whole pipeline operation including retries.

Separately, business code applies deadlines with linked cancellation tokens. The risk
service, for example, cancels parallel factor evaluation after a configured deadline and
degrades to manual review. That deadline is independent of the HTTP attempt timeout: the
caller decides how long it is willing to wait for the decision.

When an attempt times out, `TimeoutRejectedException` maps to `504 UPSTREAM_TIMEOUT`.

## Concurrency limiter as a bulkhead

A concurrency limiter caps in-flight calls per pipeline. With `QueueLimit = 0`, excess
concurrent requests are rejected immediately with `RateLimiterRejectedException`, mapped to
`429 RATE_LIMIT_OR_BULKHEAD_EXCEEDED`.

This protects two things:

- The downstream service from unbounded fan-in.
- The caller from spending its whole thread/task budget on one dependency.

The exception name contains “rate limiter” because Polly v8 models concurrency limiting and
rate limiting with the same primitives. In Delta this limiter functions as a bulkhead.

## What the pipeline does not solve

Resilience policies cannot fix:

- **Non-idempotent retries:** a policy cannot know whether a POST is safe to repeat.
- **Unbounded queueing:** `QueueLimit = 0` rejects rather than waiting; that is deliberate.
- **Poison responses:** a `200` with an invalid body is a parsing/validation problem, not a
  transient network fault.
- **Bad fallbacks:** automatic retries must not hide a required business failure; manual
  review fallback is explicit in the risk service.
- **Missing observability:** circuit state and retry attempts must be visible in metrics and
  logs to be operated.

## Failure mapping summary

| Failure | Exception | HTTP result |
| :--- | :--- | :---: |
| Dependency down repeatedly | `BrokenCircuitException` | `503 CIRCUIT_BREAKER_OPEN` |
| Attempt/total timeout | `TimeoutRejectedException` | `504 UPSTREAM_TIMEOUT` |
| Bulkhead full | `RateLimiterRejectedException` | `429 RATE_LIMIT_OR_BULKHEAD_EXCEEDED` |
| Downstream problem | `DownstreamProblemException` | Original status |
| Unexpected network failure | `HttpRequestException` | `502 UPSTREAM_UNAVAILABLE` |

## Chaos evidence

The chaos suite exercises resilience assumptions directly:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Relevant scenarios in
[`HighLoadAndChaosTests.cs`](../../../tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs):

- risk dependency always fails → requests fail and idempotency locks release,
- slow rule cache exceeds deadline → manual review fallback,
- rate limiter KV failure → local fallback,
- stream poison pills → valid events still processed.

These are deterministic invariants, not performance claims. See Series 3 for benchmark
methodology.

## Design-defense questions

1. Why is `MaxRetryAttempts = 1` combined with a false predicate instead of setting zero?
2. What happens if total timeout is shorter than attempt timeout?
3. How does a circuit breaker interact with an open idempotency lock on the caller side?
4. Why set `QueueLimit = 0` on the concurrency limiter? What is the trade-off?
5. Why should retry jitter be enabled?
6. Which failures should degrade to a business fallback rather than an HTTP error?

## Next reading

- [Series 0, Part 3 — Calling Downstream Services Safely](../series-0-building-production-dotnet10-service/part-03-calling-downstream-services-safely.md)
- [Series 3, Part 1 — Benchmarking Honestly](../series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
