---
title: "Backpressure and Noisy Neighbors: Rate Limits, Concurrency Limiters & Bulkheads"
series: "series-3-reliability-performance-lab"
part: 2
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["backpressure"]
prerequisites: ["series-3/part-01"]
code_refs: ["services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs", "services/Delta.EdgeGateway/Controllers/EdgeGatewayController.cs", "libs/Delta.Observability/DeltaResilienceExtensions.cs", "libs/Delta.Cache/CachePrimitives.cs", "libs/Delta.Cache/RedisDistributedKV.cs"]
tests: ["tests/Delta.EdgeGateway.Tests/EdgeGatewayTests.cs", "tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["performance", "dotnet", "resilience", "architecture"]
---

# Backpressure and Noisy Neighbors: Rate Limits, Concurrency Limiters & Bulkheads

> In a multi-tenant platform, one misbehaving tenant must not degrade everyone else, and one
> slow dependency must not consume all outbound capacity. This article covers the layers of
> load shedding in Delta System and how to validate them with deterministic tests.

## TL;DR

- Rate-limit per tenant at the edge; return `429` with a problem body and remaining quota.
- Use a fixed-window Lua counter in Redis for shareable limits and an in-process fallback
  when Redis is unavailable.
- Use concurrency limiters (bulkheads) per downstream client with `QueueLimit = 0` to shed
  excess work immediately.
- Apply timeouts at both attempt and operation level; reject early rather than queueing
  indefinitely.
- Verify isolation with a noisy-neighbor test: attacker requests are throttled, VIP tenant is
  unaffected.

## What backpressure is not

Backpressure is not “make queues longer.” Unbounded queues convert an overload into a memory
outage and high latency for everyone. In Delta, backpressure means **rejecting work early**
when a tenant or dependency exceeds its budget, with an explicit response.

Three rejection surfaces:

1. **Tenant quota** at the gateway (per-tenant fairness).
2. **Concurrency limit** per downstream client (dependency protection).
3. **Deadline** in business fan-out (latency protection).

## Layer 1: tenant rate limiting at the edge

[`TenantTokenBucketRateLimiter`](../../../services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs)
is invoked by `EdgeGatewayController` before forwarding:

```csharp
var remaining = await _rateLimiter.CheckAndConsumeTokenAsync(tenantId, cancellationToken);
Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
```

The key includes tenant and epoch second:

```text
delta:ratelimit:{tenantId}:{epochSecond}
```

Redis executes a fixed-window Lua script atomically:

```lua
local current = tonumber(redis.call('GET', key) or '0')
if current + 1 > capacity then
    return -1
end
current = redis.call('INCR', key)
if current == 1 then
    redis.call('EXPIRE', key, windowSeconds)
end
return capacity - current
```

If result is `-1`, the limiter throws:

```text
429 TENANT_RATE_LIMIT_EXCEEDED
```

Why atomic? Without Lua, concurrent gateway pods could both read a count below capacity and
both increment past the limit.

### Fixed window trade-off

Fixed windows are cheap and predictable but allow up to roughly twice the capacity across a
window boundary (a burst at the end of second N and start of second N+1). Choose capacity
with that in mind. If strict smoothness is required, use the token-bucket script already
available in `RedisDistributedKV` or a sliding-window algorithm.

### Redis failure fallback

If the distributed KV throws, the limiter falls back to an in-process fixed-window limiter
(`InMemoryDistributedKV`):

```csharp
catch (Exception)
{
    remaining = await _localFallback.EvaluateFixedWindowAsync(...);
}
```

This preserves availability when Redis is down, at the cost of per-pod limits instead of a
global tenant limit. That is an explicit trade-off; document and monitor it. In-memory
fallback is not a global quota enforcement mechanism.

## Layer 2: per-client concurrency limits

`AddDeltaResilience` configures a standard resilience pipeline with a concurrency limiter:

```csharp
standard.RateLimiter.DefaultRateLimiterOptions.PermitLimit = settings.ConcurrencyLimit;
standard.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
standard.RateLimiter.DefaultRateLimiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
```

`QueueLimit = 0` means excess concurrent calls are rejected immediately with
`RateLimiterRejectedException`, mapped by the problem handler to `429`
`RATE_LIMIT_OR_BULKHEAD_EXCEEDED`.

Why limit per client? Suppose risk evaluation becomes slow. Without a per-client limit, every
incoming request could pile into `HttpClient` calls, exhausting tasks/sockets and delaying
unrelated calls. A cap isolates the failure to the affected dependency.

Capacity sizing should come from measurement: measure dependency latency and pool capacity,
then compute how many concurrent calls you want to allow before rejection (see [Part 6 — Capacity Math](part-06-capacity-math-for-dotnet-systems.md)). Do not invent a permit count without a reason.

## Layer 3: deadlines in business code

Timeouts at the HTTP layer are not enough for fan-out logic. The risk service uses a linked
cancellation token:

```csharp
using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, _deadlineMillis)));

await Task.WhenAll(velocityTask, ruleTask, anomalyTask).WaitAsync(deadline.Token);
```

On timeout it returns `ManualReviewRequired`, choosing a business degradation over a stalled
request. This bounds the checkout path even if a signal source hangs.

## How the layers compose

| Layer | Protects | Failure response |
| :--- | :--- | :--- |
| Gateway tenant limit | Other tenants from one noisy tenant | `429 TENANT_RATE_LIMIT_EXCEEDED` |
| Client concurrency limiter | Dependency and caller from overload | `429 RATE_LIMIT_OR_BULKHEAD_EXCEEDED` |
| Attempt/total timeout | Caller from awaiting a slow dependency forever | `504 UPSTREAM_TIMEOUT` |
| Circuit breaker | Dependency from repeated failed calls | `503 CIRCUIT_BREAKER_OPEN` |
| Business deadline | Checkout latency budget | Manual-review fallback |

Each layer has a distinct purpose; retries are disabled for mutations so a rejected request
is not silently amplified.

## Noisy neighbor test

`HighLoadAndChaosTests.Backpressure_NoisyNeighborThrottledWithoutAffectingVipTenant`
validates isolation with a fixed time provider and capacity `100`:

1. Send 250 requests for `tenant-noisy-attacker`.
2. Expect exactly 100 allowed and 150 rejected with `429 TENANT_RATE_LIMIT_EXCEEDED`.
3. Send 100 requests for `tenant-vip-enterprise`.
4. Expect all 100 allowed.

This test is deterministic because time is frozen and the in-memory KV implements the same
fixed-window semantics. It proves the limiter’s per-tenant isolation, not production load
saturation. For production evidence, run the k6 scenario with real Redis and record results.

## Operations and tuning

Monitor:

- rejected requests by tenant and reason (`429` rate vs bulkhead),
- `X-RateLimit-Remaining` distribution for near-limit tenants,
- downstream client concurrency and queue rejection counts,
- timeout and circuit-breaker open counts.

Alerts to consider:

- sustained `429` spikes for a business-critical tenant (quota too low or abuse),
- circuit breaker open for longer than a dependency recovery window,
- global fallback activations (Redis unavailable).

Be careful not to hide overload: a system that always returns `429` “successfully” while
latency silently grows is not healthy. Pair rejection metrics with saturation metrics.

## Failure modes

| Failure | Symptom | Mitigation |
| :--- | :--- | :--- |
| Redis unavailable | Per-pod fallback; global quota not enforced | Alert, capacity headroom, Redis HA |
| Limit too low | Legitimate tenant receives `429` | Tune from traffic evidence; communicate quota |
| Limit too high | Downstream overloaded | Lower limit or add bulkhead |
| Fixed window boundary burst | Short double-capacity spike | Token bucket/sliding window if needed |
| Synchronous queues | Latency explosion and memory growth | Keep `QueueLimit = 0` for shed-first behavior |
| Business deadline missing | Slow factor stalls checkout | Linked deadline tokens in fan-out |

## Prove it

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
dotnet test tests/Delta.EdgeGateway.Tests/Delta.EdgeGateway.Tests.csproj -c Release
```

Gateway tests include rate-limit exceeded `429`, remaining header, and downstream problem
forwarding. Chaos tests include noisy-neighbor isolation and Redis-failure fallback.

## Design-defense questions

1. Why does the gateway return `429` instead of queueing tenant requests?
2. What is the correctness difference between Redis-backed and in-memory fallback limits?
3. Why set `QueueLimit = 0` on the resilience concurrency limiter? What would change with a
   queue?
4. How would you choose the tenant burst capacity?
5. Where should retries be allowed, and how do they interact with rate limits?
6. What signals would tell you a rate limit is misconfigured?

## Next reading

- [Series 3, Part 1 — Benchmarking Honestly](part-01-benchmarking-honestly.md)
- [Series 0, Part 3 — Calling Downstream Services Safely](../series-0-building-production-dotnet10-service/part-03-calling-downstream-services-safely.md)
- [Series 2, Part 2 — Resilience in .NET with Polly v8](../series-2-production-dotnet10-deep-dives/part-02-resilience-with-polly-v8.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
