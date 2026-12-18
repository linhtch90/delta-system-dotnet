---
title: "Redis for Payments: Idempotency, Caching & Atomic Lua Without Race Conditions"
series: "series-0-building-production-dotnet10-service"
part: 5
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["redis-basics"]
prerequisites: ["series-0/part-03"]
code_refs: ["libs/Delta.Cache/CachePrimitives.cs", "libs/Delta.Cache/RedisDistributedKV.cs", "libs/Delta.Cache/InMemoryDistributedKV.cs", "libs/Delta.Cache/IdempotencyServices.cs", "libs/Delta.Cache/TwoTierNearCache.cs", "services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs", "services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs"]
tests: ["tests/Delta.Cache.Tests/CacheTests.cs", "tests/Delta.IngestionService.Tests/IngestionServiceTests.cs", "tests/Delta.EdgeGateway.Tests/EdgeGatewayTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Cache.Tests/Delta.Cache.Tests.csproj -c Release"]
devto_tags: ["redis", "dotnet", "caching", "idempotency"]
---

# Redis for Payments: Idempotency, Caching & Atomic Lua Without Race Conditions

> Redis is fast, but speed is not the interesting part. The interesting part is using it
> safely: atomic locks with ownership, cache keys with invalidation, and local fallbacks when
> the cluster is unreachable. This article walks through Delta System’s cache and idempotency
> primitives.

## TL;DR

- Redis is the first line of defense for idempotency and rate limiting; database constraints
  remain the financial backstop.
- Idempotency uses a token-owned lock and completed response value with explicit TTLs.
- Atomic state transitions run in Lua so read–check–write cannot interleave.
- A two-tier near cache combines `IMemoryCache` (L1) and Redis (L2) with single-flight
  loading and pub/sub invalidation.
- Every primitive has a deterministic in-memory implementation for offline tests and partial
  outages.

## What Redis is trusted to do

In Delta System, Redis participates in three roles:

| Role | Key prefix | Data | Why Redis |
| :--- | :--- | :--- | :--- |
| Idempotency | `delta:idempotency:` | lock owner token or cached receipt JSON | Sub-millisecond request deduplication |
| Rate limiting | `delta:ratelimit:` | fixed-window counters | Per-tenant load shedding at the edge |
| Near cache | `delta:analytics:summary:` | cached read-model JSON | Absorb dashboard reads |

It is never the source of truth for balances. That separation is essential: cache loss or a
split-brain failover degrades performance and deduplication, but the ledger database still
enforces unique transaction IDs and version concurrency.

## Idempotency: acquire, complete, replay, release

The idempotency state machine has two stored value shapes:

- **In progress:** the owner’s lock token (random GUID string).
- **Completed:** `D` followed by the serialized response JSON.

The flow in
[`IngestionOrchestrationUseCase`](../../../services/Delta.IngestionService/UseCases/IngestionOrchestrationUseCase.cs):

1. **Lookup** the key.
   - Missing → proceed.
   - Starts with `D` → replay the stored receipt with `200`.
   - Anything else → another request owns the lock → `409`.
2. **Acquire** a lock token with a TTL.
3. **Execute** the fast path.
4. **Complete** by replacing the lock token with `D` + receipt JSON and a 24-hour TTL.
5. **Release** by deleting the key only if the stored value is still this request’s token.

The owner check matters. Suppose request A acquired the lock, exceeded its lease, and request
B acquired a new lock. If A then calls release, a naive `DEL key` would delete B’s lock. The
release script compares values first.

## Why Lua instead of GET-then-SET

Consider `CompleteIdempotencyAsync` implemented as:

```csharp
var existing = await kv.GetAsync(key);
if (existing != lockToken) return false;
await kv.SetAsync(key, "D" + json, ttl);
```

Two commands mean two round trips and a race window: another owner could acquire the key
between `GET` and `SET`, and this code would overwrite the new lock.

The Lua script in
[`CachePrimitives.cs`](../../../libs/Delta.Cache/CachePrimitives.cs) executes the check and
write atomically on the Redis server:

```lua
local existing = redis.call('GET', KEYS[1])
if existing and existing ~= ARGV[1] and string.sub(existing, 1, 1) ~= 'D' then
    return 0
end
redis.call('SET', KEYS[1], 'D' .. ARGV[2], 'EX', tonumber(ARGV[3]))
return 1
```

Acquire and release use the same pattern. The `.NET` implementation in
[`RedisDistributedKV`](../../../libs/Delta.Cache/RedisDistributedKV.cs) evaluates these
scripts with `ScriptEvaluateAsync`.

An important testability property: the interface `IDistributedKV` exposes the state
transitions, not raw Redis commands. Tests use
[`InMemoryDistributedKV`](../../../libs/Delta.Cache/InMemoryDistributedKV.cs), which
implements identical semantics with a lock around the state machine.

## Two-tier near cache

`TwoTierNearCache` combines:

- **L1:** in-process `IMemoryCache`, bounded TTL, per-instance.
- **L2:** `IDistributedKV`, shared across pods.

Reading a key:

1. Check L1 and return on hit.
2. Check L2 and populate L1 on hit.
3. On miss, coalesce concurrent loaders for the same key through a single-flight entry.
4. Store the loaded value in L2 and L1 when a TTL is provided.

Single-flight loading collapses a stampede: if 50 dashboard requests hit a cold key during a
flash sale, the loader runs once and all callers await the same task.

Invalidation:

```csharp
public void Invalidate(string key)
{
    InvalidateLocal(key);
    _ = _distributedKv.DeleteAsync(key);
    _ = _distributedKv.PublishAsync(_invalidationChannel, key);
    CacheInvalidations.Add(1);
}
```

Publishing a message on `delta:cache:invalidate:analytics` lets other pods drop their L1
entry. Subscribers are registered through `SubscribeAsync` when the cache is created with
subscription enabled.

Metrics counters (`delta.cache.hits`, `delta.cache.misses`, `delta.cache.invalidations`)
allow operators to see whether L1 or L2 is doing the work.

## Local failure fallbacks

Redis can be unreachable. Two behaviors matter:

1. **Rate limiting:** `TenantTokenBucketRateLimiter` uses the distributed KV; if it throws,
   it falls back to an in-process fixed-window limiter instead of rejecting every request.
2. **Caching:** if L2 is unavailable, the loader still executes and L1 still caches results.
   With `InMemoryDistributedKV` in tests and local mode, no Redis server is needed.

The same abstraction allows a staging environment to run with in-memory primitives while
production wires `RedisDistributedKV`.

## Fixed-window rate limiting

The gateway’s per-tenant limiter keys each bucket by
`delta:ratelimit:{tenant}:{epochSecond}` and applies a Lua script that increments and sets
expiry atomically. It returns either remaining tokens or `-1` when the tenant is over budget.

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

A fixed window allows bursts at window boundaries—a known trade-off compared with sliding
logs or token buckets. It is cheap, easy to reason about, and adequate for tenant isolation
where the budget is the goal.

## Failure modes and design limits

| Failure | Impact | Safeguard |
| :--- | :--- | :--- |
| Redis slow/unreachable | Idempotency falls back to in-memory overrides or rejects; rate limits use local fallback | In-memory KV, retries at caller, DB constraints |
| Lock TTL expires during long execution | Another request can proceed while first still runs | Short execution path; ledger unique ID; TTL tuning |
| Cache invalidation message lost | Other pods serve stale L1 until TTL | Bounded L1 TTL |
| Concurrent cache misses | Stampede | Single-flight loader |
| Redis failover loses recent writes | Receipt cache absent or lock lost | Ledger unique IDs + versioning remain authoritative |
| Large cache values | Memory pressure and latency | Small cached summaries, bounded TTL |

## Prove it

```bash
dotnet test tests/Delta.Cache.Tests/Delta.Cache.Tests.csproj -c Release
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
dotnet test tests/Delta.EdgeGateway.Tests/Delta.EdgeGateway.Tests.csproj -c Release
```

Cache tests cover fixed-window reset, token bucket refill, acquire/complete/replay, wrong-owner
release, concurrent single-winner acquire, near-cache L1/L2 behavior, and invalidation
publishing. Ingestion tests cover replay and conflict semantics; gateway tests cover rate
limiting and fallback.

## Design-defense questions

1. Why does completing an idempotency record use Lua rather than two simple commands?
2. What is the worst outcome of an idempotency lock expiring while the request is still
   running, and which layer prevents a double charge?
3. Why does L1 invalidation need a TTL even with pub/sub?
4. How does single-flight loading change latency and load during a flash sale?
5. Why is a fixed-window limiter simpler than a sliding window, and where does it misbehave?
6. When should Redis be a hard dependency versus a degradeable one?

## Next reading

- [Series 0, Part 4 — Persistence Without Surprises](part-04-persistence-and-outbox.md)
- [Series 2, Part 5 — Two-Tier Near Cache Internals](../series-2-production-dotnet10-deep-dives/part-05-two-tier-near-cache-internals.md)
- [Series 3, Part 1 — Benchmarking Honestly](../series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
