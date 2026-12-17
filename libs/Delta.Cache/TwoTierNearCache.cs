using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Delta.Common.Domain;
using Microsoft.Extensions.Caching.Memory;

namespace Delta.Cache;

public interface ITwoTierNearCache
{
    Task<T> GetOrLoadAsync<T>(string key, Func<CancellationToken, Task<T>> loader, TimeSpan? ttl = null, CancellationToken cancellationToken = default);
    void Invalidate(string key);
    void InvalidateLocal(string key);
}

public sealed class TwoTierNearCache : ITwoTierNearCache
{
    private readonly IMemoryCache _localCache;
    private readonly IDistributedKV _distributedKv;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _singleFlight = new(StringComparer.Ordinal);
    private readonly bool _subscribeInvalidation;
    private readonly string _invalidationChannel = CacheKeyPrefixes.CacheChannelPrefix + "analytics";

    private static readonly Counter<long> CacheHits = Delta.Observability.DeltaDiagnostics.Meter.CreateCounter<long>("delta.cache.hits");
    private static readonly Counter<long> CacheMisses = Delta.Observability.DeltaDiagnostics.Meter.CreateCounter<long>("delta.cache.misses");
    private static readonly Counter<long> CacheInvalidations = Delta.Observability.DeltaDiagnostics.Meter.CreateCounter<long>("delta.cache.invalidations");

    public TwoTierNearCache(IMemoryCache localCache, IDistributedKV distributedKv, TimeProvider? timeProvider = null, bool subscribeInvalidation = true)
    {
        _localCache = localCache;
        _distributedKv = distributedKv;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _subscribeInvalidation = subscribeInvalidation;
        if (_subscribeInvalidation)
        {
            _ = _distributedKv.SubscribeAsync(
                _invalidationChannel,
                message =>
                {
                    InvalidateLocal(message);
                    return Task.CompletedTask;
                });
        }
    }

    public async Task<T> GetOrLoadAsync<T>(string key, Func<CancellationToken, Task<T>> loader, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
    {
        if (_localCache.TryGetValue<object?>(key, out var local) && local is not null)
        {
            CacheHits.Add(1, new KeyValuePair<string, object?>("layer", "L1"));
            return (T)local;
        }

        var distributed = await _distributedKv.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (distributed is not null)
        {
            var deserialized = DeltaJson.Deserialize<T>(distributed);
            if (deserialized is not null)
            {
                SetLocal(key, deserialized, ttl);
                CacheHits.Add(1, new KeyValuePair<string, object?>("layer", "L2"));
                return deserialized;
            }
        }

        var flight = _singleFlight.GetOrAdd(
            key,
            _ => new Lazy<Task<object?>>(async () =>
            {
                try
                {
                    var loaded = await loader(cancellationToken).ConfigureAwait(false);
                    await _distributedKv.SetAsync(
                        key,
                        DeltaJson.Serialize(loaded),
                        ttl,
                        CancellationToken.None).ConfigureAwait(false);
                    SetLocal(key, loaded!, ttl);
                    CacheMisses.Add(1, new KeyValuePair<string, object?>("layer", "L0"));
                    return (object?)loaded;
                }
                finally
                {
                    RemoveFlight(key);
                }
            }));

        try
        {
            return (T)(await flight.Value.ConfigureAwait(false))!;
        }
        catch (OperationCanceledException)
        {
            RemoveFlight(key);
            throw;
        }
    }

    private void RemoveFlight(string key) => _ = _singleFlight.TryRemove(key, out _);

    public void Invalidate(string key)
    {
        InvalidateLocal(key);
        _ = _distributedKv.DeleteAsync(key);
        _ = _distributedKv.PublishAsync(_invalidationChannel, key);
        CacheInvalidations.Add(1);
    }

    public void InvalidateLocal(string key)
    {
        _localCache.Remove(key);
    }

    private void SetLocal(string key, object value, TimeSpan? ttl)
    {
        if (ttl is null || ttl.Value <= TimeSpan.Zero)
        {
            return;
        }

        _localCache.Set(key, value, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Size = 1
        });
    }
}
