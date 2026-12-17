namespace Delta.Cache;

public interface IDistributedKV
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    Task SetAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default);

    Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    Task<long> PublishAsync(string channel, string message, CancellationToken cancellationToken = default);

    Task SubscribeAsync(string channel, Func<string, Task> onMessage, CancellationToken cancellationToken = default);

    Task<long> EvaluateTokenBucketAsync(string key, int capacity, double refillPerSecond, long cost, TimeSpan window, CancellationToken cancellationToken = default);

    Task<long> EvaluateFixedWindowAsync(string key, int capacity, TimeSpan window, CancellationToken cancellationToken = default);
}

public interface IIdempotencyService
{
    Task<string> TryAcquireAsync(string idempotencyKey, CancellationToken cancellationToken = default);

    Task CompleteAsync(string idempotencyKey, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default);

    Task ReleaseAsync(string idempotencyKey, string lockToken, CancellationToken cancellationToken = default);

    Task<IdempotencyLookup> LookupAsync(string idempotencyKey, CancellationToken cancellationToken = default);
}

public sealed record IdempotencyLookup(IdempotencyLookup.IdempotencyState State, string? ResponseJson, string? LockToken)
{
    public enum IdempotencyState
    {
        Missing,
        Completed,
        InProgress
    }
}

public sealed record IdempotencyAcquireResult(bool Acquired, string? LockToken, string? ResponseJson)
{
    public bool CompletedReplay => !Acquired && ResponseJson is not null;
}

public static class CacheKeyPrefixes
{
    public const string IdempotencyPrefix = "delta:idempotency:";
    public const string RateLimitPrefix = "delta:ratelimit:";
    public const string CacheChannelPrefix = "delta:cache:invalidate:";
    public const string AnalyticsPrefix = "delta:analytics:summary:";
    public const string RiskPrefix = "delta:risk:evaluation:";
}

public static class IdempotencyConstants
{
    public const string LuaScript = "REDIS LUA: idempotency acquire lock with token and TTL";

    public const string CompleteLuaScript = "REDIS LUA: complete idempotency with owner check";

    public const string ReleaseLuaScript = "REDIS LUA: release idempotency lock with owner check";

    public const string TokenBucketLuaScript = "REDIS LUA: distributed token bucket";
}

public static class RateLimitLua
{
    public const string FixedWindowScript = """
        local key = KEYS[1]
        local capacity = tonumber(ARGV[1])
        local windowSeconds = tonumber(ARGV[2])
        local current = tonumber(redis.call('GET', key) or '0')
        if current + 1 > capacity then
            return -1
        end
        current = redis.call('INCR', key)
        if current == 1 then
            redis.call('EXPIRE', key, windowSeconds)
        end
        return capacity - current
        """;
}
