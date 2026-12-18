using System.Collections.Concurrent;
using Delta.Cache;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Delta.Cache.Tests;

public sealed class CacheTests
{
    [Fact]
    public async Task InMemoryKV_SetIfNotExists_TracksExpiry()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var kv = new InMemoryDistributedKV(time);

        Assert.True(await kv.SetIfNotExistsAsync("k", "v1", TimeSpan.FromSeconds(10)));
        Assert.False(await kv.SetIfNotExistsAsync("k", "v2", TimeSpan.FromSeconds(10)));
        Assert.Equal("v1", await kv.GetAsync("k"));

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.True(await kv.SetIfNotExistsAsync("k", "v2", TimeSpan.FromSeconds(10)));
        Assert.Equal("v2", await kv.GetAsync("k"));
    }

    [Fact]
    public async Task TokenBucket_ConsumesAndRefillsTokens()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var kv = new InMemoryDistributedKV(time);

        Assert.Equal(1, await kv.EvaluateTokenBucketAsync("bucket", capacity: 2, refillPerSecond: 1, cost: 1, window: TimeSpan.FromSeconds(10)));
        Assert.Equal(1, await kv.EvaluateTokenBucketAsync("bucket", capacity: 2, refillPerSecond: 1, cost: 1, window: TimeSpan.FromSeconds(10)));
        Assert.Equal(0, await kv.EvaluateTokenBucketAsync("bucket", capacity: 2, refillPerSecond: 1, cost: 1, window: TimeSpan.FromSeconds(10)));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await kv.EvaluateTokenBucketAsync("bucket", capacity: 2, refillPerSecond: 1, cost: 1, window: TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task FixedWindow_ConsumesPerWindowAndResets()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var kv = new InMemoryDistributedKV(time);

        Assert.Equal(2, await kv.EvaluateFixedWindowAsync("window", capacity: 3, window: TimeSpan.FromSeconds(1)));
        Assert.Equal(1, await kv.EvaluateFixedWindowAsync("window", capacity: 3, window: TimeSpan.FromSeconds(1)));
        Assert.Equal(0, await kv.EvaluateFixedWindowAsync("window", capacity: 3, window: TimeSpan.FromSeconds(1)));
        Assert.Equal(-1, await kv.EvaluateFixedWindowAsync("window", capacity: 3, window: TimeSpan.FromSeconds(1)));

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, await kv.EvaluateFixedWindowAsync("window", capacity: 3, window: TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task DistributedIdempotency_AcquireCompleteAndReplay()
    {
        var kv = new InMemoryDistributedKV();
        var idempotency = new DistributedIdempotencyService(kv);

        var token = await idempotency.TryAcquireAsync("idem-1");
        Assert.NotEmpty(token);

        var inProgress = await idempotency.LookupAsync("idem-1");
        Assert.Equal(IdempotencyLookup.IdempotencyState.InProgress, inProgress.State);

        await idempotency.CompleteAsync("idem-1", token, """{"ok":true}""", TimeSpan.FromMinutes(1));

        var completed = await idempotency.LookupAsync("idem-1");
        Assert.Equal(IdempotencyLookup.IdempotencyState.Completed, completed.State);
        Assert.Equal("""{"ok":true}""", completed.ResponseJson);
        Assert.Empty(await idempotency.TryAcquireAsync("idem-1"));
    }

    [Fact]
    public async Task DistributedIdempotency_ConcurrentAcquireHasSingleWinner()
    {
        var kv = new InMemoryDistributedKV();
        var service = new DistributedIdempotencyService(kv);

        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => service.TryAcquireAsync("race-key"))));

        Assert.Equal(1, results.Count(token => !string.IsNullOrEmpty(token)));
    }

    [Fact]
    public async Task DistributedIdempotency_WrongOwnerCannotRelease()
    {
        var kv = new InMemoryDistributedKV();
        var idempotency = new DistributedIdempotencyService(kv);
        var token = await idempotency.TryAcquireAsync("idem-owner");

        await idempotency.ReleaseAsync("idem-owner", "other-token");

        Assert.Equal(IdempotencyLookup.IdempotencyState.InProgress, (await idempotency.LookupAsync("idem-owner")).State);
        await idempotency.ReleaseAsync("idem-owner", token);
        Assert.Equal(IdempotencyLookup.IdempotencyState.Missing, (await idempotency.LookupAsync("idem-owner")).State);
    }

    [Fact]
    public async Task InProcessIdempotency_IsolatesKeys()
    {
        var service = new InProcessIdempotencyService();

        var token = await service.TryAcquireAsync("a");
        Assert.NotEmpty(token);
        Assert.NotEmpty(await service.TryAcquireAsync("b"));

        var lookup = await service.LookupAsync("a");
        Assert.Equal(IdempotencyLookup.IdempotencyState.InProgress, lookup.State);
        Assert.Equal(token, lookup.LockToken);
    }

    [Fact]
    public async Task NearCache_UsesL1ThenL2AndCoalescesConcurrentLoads()
    {
        var kv = new InMemoryDistributedKV();
        var cache = new TwoTierNearCache(new MemoryCache(new MemoryCacheOptions()), kv, subscribeInvalidation: false);
        var loads = 0;

        var first = await cache.GetOrLoadAsync(
            "summary-1",
            async token =>
            {
                Interlocked.Increment(ref loads);
                await Task.Delay(25, token);
                return new CacheValue("v1");
            },
            TimeSpan.FromMinutes(1));
        var second = await cache.GetOrLoadAsync("summary-1", _ => Task.FromResult(new CacheValue("v2")), TimeSpan.FromMinutes(1));

        Assert.Equal("v1", first.Value);
        Assert.Equal("v1", second.Value);
        Assert.Equal(1, loads);

        var otherNodeCache = new TwoTierNearCache(new MemoryCache(new MemoryCacheOptions()), kv, subscribeInvalidation: false);
        var fromL2 = await otherNodeCache.GetOrLoadAsync("summary-1", _ => Task.FromResult(new CacheValue("v3")), TimeSpan.FromMinutes(1));
        Assert.Equal("v1", fromL2.Value);
    }

    [Fact]
    public async Task NearCache_InvalidationClearsLocalAndPublishes()
    {
        var kv = Substitute.For<IDistributedKV>();
        var cache = new TwoTierNearCache(new MemoryCache(new MemoryCacheOptions()), kv, subscribeInvalidation: false);
        var loads = 0;

        await cache.GetOrLoadAsync("key", _ =>
        {
            loads++;
            return Task.FromResult(new CacheValue("a"));
        }, TimeSpan.FromMinutes(1));
        cache.Invalidate("key");
        await cache.GetOrLoadAsync("key", _ =>
        {
            loads++;
            return Task.FromResult(new CacheValue("b"));
        }, TimeSpan.FromMinutes(1));

        Assert.Equal(2, loads);
        await kv.Received(1).DeleteAsync("key");
        await kv.Received(1).PublishAsync(Arg.Any<string>(), "key");
    }

    private sealed record CacheValue(string Value);

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
