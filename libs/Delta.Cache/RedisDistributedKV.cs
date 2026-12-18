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

    public async Task<string> AcquireIdempotencyAsync(string key, string lockToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            IdempotencyConstants.LuaScript,
            keys: new RedisKey[] { key },
            values: new RedisValue[] { lockToken, (int)Math.Max(1, ttl.TotalSeconds) }).ConfigureAwait(false);
        return result.IsNull ? string.Empty : result.ToString();
    }

    public async Task<bool> CompleteIdempotencyAsync(string key, string lockToken, string responseJson, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            IdempotencyConstants.CompleteLuaScript,
            keys: new RedisKey[] { key },
            values: new RedisValue[] { lockToken, responseJson, (int)Math.Max(1, ttl.TotalSeconds) }).ConfigureAwait(false);
        return !result.IsNull && Convert.ToInt64(result.ToString(), System.Globalization.CultureInfo.InvariantCulture) == 1L;
    }

    public async Task<bool> ReleaseIdempotencyAsync(string key, string lockToken, CancellationToken cancellationToken = default)
    {
        var database = _multiplexer.GetDatabase();
        var result = await database.ScriptEvaluateAsync(
            IdempotencyConstants.ReleaseLuaScript,
            keys: new RedisKey[] { key },
            values: new RedisValue[] { lockToken }).ConfigureAwait(false);
        return !result.IsNull && Convert.ToInt64(result.ToString(), System.Globalization.CultureInfo.InvariantCulture) == 1L;
    }
}
