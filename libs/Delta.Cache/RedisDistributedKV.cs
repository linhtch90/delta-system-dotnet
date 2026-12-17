using StackExchange.Redis;

namespace Delta.Cache;

public sealed class RedisDistributedKV : IDistributedKV
{
    private readonly IConnectionMultiplexer _multiplexer;

    public RedisDistributedKV(IConnectionMultiplexer multiplexer)
    {
        _multiplexer = multiplexer;
    }

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var value = await database.StringGetAsync(key).ConfigureAwait(false);
        return value.HasValue ? value.ToString() : null;
    }

    public async Task SetAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        if (expiry is null)
        {
            await database.StringSetAsync(key, value).ConfigureAwait(false);
            return;
        }

        await database.StringSetAsync(key, value, new Expiration(expiry.Value)).ConfigureAwait(false);
    }

    public async Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        return await database.StringSetAsync(key, value, expiry, When.NotExists).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        return await database.KeyDeleteAsync(key).ConfigureAwait(false);
    }

    public async Task<long> PublishAsync(string channel, string message, CancellationToken cancellationToken = default)
    {
        var subscriber = _multiplexer.GetSubscriber();
        return await subscriber.PublishAsync(RedisChannel.Literal(channel), message).ConfigureAwait(false);
    }

    public async Task SubscribeAsync(string channel, Func<string, Task> onMessage, CancellationToken cancellationToken = default)
    {
        var subscriber = _multiplexer.GetSubscriber();
        await subscriber.SubscribeAsync(RedisChannel.Literal(channel), async (_, message) =>
        {
            try
            {
                await onMessage(message.ToString()).ConfigureAwait(false);
            }
            catch
            {
            }
        }).ConfigureAwait(false);
    }

    public async Task<long> EvaluateTokenBucketAsync(string key, int capacity, double refillPerSecond, long cost, TimeSpan window, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var windowMillis = (long)Math.Max(1, window.TotalMilliseconds);
        var result = await database.ScriptEvaluateAsync(
            IdempotencyConstants.TokenBucketLuaScript,
            keys: new RedisKey[] { key },
            values: new RedisValue[] { capacity, refillPerSecond, cost, windowMillis }).ConfigureAwait(false);

        return result.IsNull ? 0L : Convert.ToInt64(result.ToString(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<long> EvaluateFixedWindowAsync(string key, int capacity, TimeSpan window, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            RateLimitLua.FixedWindowScript,
            keys: new RedisKey[] { key },
            values: new RedisValue[] { capacity, (int)Math.Max(1, window.TotalSeconds) }).ConfigureAwait(false);
        return result.IsNull ? -1L : Convert.ToInt64(result.ToString(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<string?> TryAcquireAsyncViaLuaAsync(string key, string lockToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            "local existing = redis.call('GET', KEYS[1]) if existing then return existing end redis.call('SET', KEYS[1], ARGV[1], 'EX', tonumber(ARGV[2]), 'NX') return 'ACQUIRED:' .. ARGV[1]",
            keys: new RedisKey[] { key },
            values: new RedisValue[] { lockToken, (int)ttl.TotalSeconds }).ConfigureAwait(false);
        return result.IsNull ? null : result.ToString();
    }
}
