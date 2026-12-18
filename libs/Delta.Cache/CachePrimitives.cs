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

    Task<string> AcquireIdempotencyAsync(string key, string lockToken, TimeSpan ttl, CancellationToken cancellationToken = default);

    Task<bool> CompleteIdempotencyAsync(string key, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default);

    Task<bool> ReleaseIdempotencyAsync(string key, string lockToken, CancellationToken cancellationToken = default);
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
    public const string AcquiredPrefix = "ACQUIRED:";
    public const string CompletedPrefix = "D";

    public const string LuaScript = """
        local existing = redis.call('GET', KEYS[1])
        if existing then
            return existing
        end
        redis.call('SET', KEYS[1], ARGV[1], 'EX', tonumber(ARGV[2]))
        return 'ACQUIRED:' .. ARGV[1]
        """;

    public const string CompleteLuaScript = """
        local existing = redis.call('GET', KEYS[1])
        if existing and existing ~= ARGV[1] and string.sub(existing, 1, 1) ~= 'D' then
            return 0
        end
        redis.call('SET', KEYS[1], 'D' .. ARGV[2], 'EX', tonumber(ARGV[3]))
        return 1
        """;

    public const string ReleaseLuaScript = """
        local existing = redis.call('GET', KEYS[1])
        if existing == ARGV[1] then
            return redis.call('DEL', KEYS[1])
        end
        return 0
        """;

    public const string TokenBucketLuaScript = """
        local key = KEYS[1]
        local capacity = tonumber(ARGV[1])
        local refillPerSecond = tonumber(ARGV[2])
        local cost = tonumber(ARGV[3])
        local windowMillis = tonumber(ARGV[4])

        local nowResult = redis.call('TIME')
        local nowMillis = tonumber(nowResult[1]) * 1000 + math.floor(tonumber(nowResult[2]) / 1000)

        local bucket = redis.call('HMGET', key, 'tokens', 'updatedAt')
        local tokens = tonumber(bucket[1])
        local updatedAt = tonumber(bucket[2])

        if tokens == nil then
            tokens = capacity
            updatedAt = nowMillis
        elseif nowMillis > updatedAt then
            local elapsedSeconds = (nowMillis - updatedAt) / 1000.0
            tokens = math.min(capacity, tokens + elapsedSeconds * refillPerSecond)
            updatedAt = nowMillis
        end

        if tokens >= cost then
            tokens = tokens - cost
            redis.call('HSET', key, 'tokens', tostring(tokens), 'updatedAt', tostring(updatedAt))
            redis.call('PEXPIRE', key, windowMillis)
            return 1
        end

        redis.call('HSET', key, 'tokens', tostring(tokens), 'updatedAt', tostring(updatedAt))
        redis.call('PEXPIRE', key, windowMillis)
        return 0
        """;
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
