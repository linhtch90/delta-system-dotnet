---
title: "Two-Tier Near Cache Internals: Single-Flight, Pub/Sub Invalidation & Redis Lua"
series: "series-2-production-dotnet10-deep-dives"
part: 5
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["cache-redis-deep-dive"]
prerequisites: ["series-0/part-05"]
code_refs: ["libs/Delta.Cache/TwoTierNearCache.cs", "libs/Delta.Cache/CachePrimitives.cs", "libs/Delta.Cache/IdempotencyServices.cs", "libs/Delta.Cache/RedisDistributedKV.cs", "libs/Delta.Cache/InMemoryDistributedKV.cs", "services/Delta.QueryService/Services/AnalyticsQueryService.cs", "libs/Delta.Observability/DeltaDiagnostics.cs"]
tests: ["tests/Delta.Cache.Tests/CacheTests.cs", "tests/Delta.QueryService.Tests/QueryServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Cache.Tests/Delta.Cache.Tests.csproj -c Release"]
devto_tags: ["dotnet", "redis", "caching", "performance"]
---

# Two-Tier Near Cache Internals: Single-Flight, Pub/Sub Invalidation & Redis Lua

> Caching is easy until concurrency and invalidation arrive. This deep dive covers the
> internals of Delta System’s near cache: how L1 and L2 cooperate, how single-flight avoids
> stampedes, how invalidation crosses pods, and why idempotency and rate limits need atomic
> scripts rather than read-modify-write sequences.

## TL;DR

- L1 (`IMemoryCache`) serves local reads; L2 (`IDistributedKV`) is shared across pods.
- Concurrent misses for one key collapse to a single loader call through a single-flight map.
- Invalidation removes L1 and L2 entries and publishes a channel message for other pods.
- L1 TTL is a required safety net because pub/sub delivery is best-effort.
- Redis idempotency and fixed-window rate limiting use Lua for atomic state transitions.
- Every interface has a deterministic in-memory implementation used by tests and fallbacks.

## Why two tiers

A single remote cache adds a network round trip to every read. A single local cache is fast
but inconsistent across instances and lost on restart.

Delta combines them:

| Tier | Implementation | Strength | Weakness |
| :--- | :--- | :--- | :--- |
| L1 | `IMemoryCache` | Microsecond reads, per-process | Stale across pods; lost on restart |
| L2 | Redis via `IDistributedKV` | Shared and durable across pod restarts | Network round trip |

The read path prioritizes speed and avoids duplicate work:

```text
L1 hit  → return
L2 hit  → populate L1 → return
miss    → single-flight loader → store L2 + L1 → return
```

## Single-flight loading

A cold key under heavy concurrency is a classic stampede: hundreds of callers all miss and
all hit the database.

`TwoTierNearCache` keeps a map of in-flight loads keyed by cache key:

```csharp
var flight = _singleFlight.GetOrAdd(
    key,
    _ => new Lazy<Task<object?>>(async () =>
    {
        try
        {
            var loaded = await loader(cancellationToken).ConfigureAwait(false);
            await _distributedKv.SetAsync(key, DeltaJson.Serialize(loaded), ttl, CancellationToken.None);
            SetLocal(key, loaded!, ttl);
            return loaded;
        }
        finally
        {
            RemoveFlight(key);
        }
    }));

return (T)(await flight.Value.ConfigureAwait(false))!;
```

Consequences:

- One loader executes per key while the flight is active.
- The flight entry is removed when the loader completes or is cancelled.
- The loaded value is written to L2 and L1 when a TTL is supplied.

Operational notes:

- The loader receives the first caller’s cancellation token. If that caller disconnects,
  waiters may observe cancellation; for shared workloads consider linking a short timeout to
  the load rather than only a single request token.
- The map is per-process; it coalesces within a pod, not across pods. L2 still reduces
  database load across pods.
- Values are stored as JSON strings, keeping the abstraction independent of serialization
  frameworks.

## Invalidation across pods

`Invalidate` does three things:

```csharp
public void Invalidate(string key)
{
    InvalidateLocal(key);
    _ = _distributedKv.DeleteAsync(key);
    _ = _distributedKv.PublishAsync(_invalidationChannel, key);
    CacheInvalidations.Add(1);
}
```

1. **Remove the local entry** immediately for the caller’s pod.
2. **Delete the L2 key** so a later L1 miss cannot repopulate from stale L2.
3. **Publish the key** on the invalidation channel so other pods drop their L1 copy.

When `TwoTierNearCache` is constructed with subscription enabled, it subscribes and calls
`InvalidateLocal` for each message.

Limitations to design around:

- Pub/sub is best-effort; a disconnected pod can miss messages.
- Therefore every L1 entry must have a bounded TTL (`SetLocal` only caches when a TTL is
  provided).
- Deleting L2 and publishing are fire-and-forget tasks in the current implementation; if
  strict ordering matters, callers should refresh from authoritative data or wait for the
  writer path.
- Invalidation of a read model is eventually consistent by nature.

## Metrics and observability

Counters emitted from the cache:

| Meter name | Type | Meaning |
| :--- | :--- | :--- |
| `delta.cache.hits` | Counter | L1 or L2 hits (tagged with `layer`) |
| `delta.cache.misses` | Counter | Loader executions |
| `delta.cache.invalidations` | Counter | Explicit invalidations |

With OTLP metrics enabled these flow to the collector and Prometheus, letting you compare
hit ratios across pods and detect invalidation storms.

## Redis Lua: atomic state machines

Two commands are not an atomic operation. Delta’s Redis primitives run multi-step checks
inside Lua scripts on the server.

### Idempotency acquire

```lua
local existing = redis.call('GET', KEYS[1])
if existing then
    return existing
end
redis.call('SET', KEYS[1], ARGV[1], 'EX', tonumber(ARGV[2]))
return 'ACQUIRED:' .. ARGV[1]
```

The script atomically checks for an existing record and writes the owner token. Callers
interpret the result:

- `ACQUIRED:<token>` → this request owns the lock,
- an existing token or completed value → return conflict or replay.

### Idempotency complete and release

Complete checks ownership before replacing the lock with `D` + JSON:

```lua
local existing = redis.call('GET', KEYS[1])
if existing and existing ~= ARGV[1] and string.sub(existing, 1, 1) ~= 'D' then
    return 0
end
redis.call('SET', KEYS[1], 'D' .. ARGV[2], 'EX', tonumber(ARGV[3]))
return 1
```

Release deletes only when the stored value equals the owner token:

```lua
local existing = redis.call('GET', KEYS[1])
if existing == ARGV[1] then
    return redis.call('DEL', KEYS[1])
end
return 0
```

The .NET interface models these state transitions explicitly
(`AcquireIdempotencyAsync`, `CompleteIdempotencyAsync`, `ReleaseIdempotencyAsync`) so an
in-memory implementation can mirror the behavior in tests.

### Fixed-window rate limiting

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

The atomicity is what prevents over-admission during bursts. Without Lua, two workers could
both read `capacity - 1` and both admit a request.

### Token bucket

The token bucket script stores `tokens` and `updatedAt` in a hash, refills based on Redis
server `TIME`, and consumes atomically. It is available for burst-tolerant limits; the
gateway’s edge limiter currently uses the simpler fixed-window script.

## Local fallback and test determinism

`IDistributedKV` has two implementations:

- `RedisDistributedKV` — StackExchange.Redis and Lua,
- `InMemoryDistributedKV` — dictionary-backed with the same API and semantics.

The in-memory implementation makes tests deterministic and lets services degrade gracefully
when Redis is not configured. Note that a per-pod in-memory fallback is not a substitute for
a shared cache for correctness; it is a degradation path.

## Failure and consistency matrix

| Scenario | Effect | Mitigation |
| :--- | :--- | :--- |
| Redis unavailable during read | Loader runs; L1 may still serve | L1 TTL; degrade to in-memory/L2-less mode |
| Pub/sub message lost | Another pod serves stale L1 | Bounded L1 TTL |
| Invalidated while loader in flight | Loader can repopulate stale value | Refresh from source; short TTL; versioned keys |
| Cache stampede | Spike in loaders | Single-flight per pod |
| Lua script bug | Broken atomicity | Keep scripts small and covered by integration tests against Redis |
| Clock/expiry drift in rate limit | Window edge bursts | Fixed window is approximate by design; choose capacity headroom |

## Prove it

```bash
dotnet test tests/Delta.Cache.Tests/Delta.Cache.Tests.csproj -c Release
dotnet test tests/Delta.QueryService.Tests/Delta.QueryService.Tests.csproj -c Release
```

Cache tests cover L1/L2 reads, single-flight coalescing, invalidation publishing, fixed-window
consumption/reset, token bucket refill, idempotency state transitions, wrong-owner release,
and concurrent acquire producing a single winner. Query tests verify cached summary behavior
and fallback when the analytical store is absent.

## Design-defense questions

1. Why do we need both a bounded L1 TTL and pub/sub invalidation?
2. What happens if a cache loader is cancelled by the first caller while other callers wait?
3. Why put state transitions in Redis Lua instead of optimistic version checks on the client?
4. When would you add a Redis Cluster backplane or versioned cache keys?
5. How can a loader repopulate a stale value after an invalidation? How would you detect it?
6. Why does an in-memory fallback help availability but not correctness for idempotency?

## Next reading

- [Series 0, Part 5 — Redis for Payments](../series-0-building-production-dotnet10-service/part-05-redis-for-payments.md)
- [Series 2, Part 4 — The Transactional Outbox in .NET](part-04-transactional-outbox-in-dotnet.md)
- [Performance guide](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
