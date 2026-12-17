using System.Globalization;
using System.Net;
using Delta.Cache;
using Delta.Common.Domain;

namespace Delta.EdgeGateway.RateLimiting;

public sealed class TenantTokenBucketRateLimiter
{
    private readonly IDistributedKV _kv;
    private readonly InMemoryDistributedKV _localFallback = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _burstCapacity;

    public TenantTokenBucketRateLimiter(IDistributedKV kv, TimeProvider timeProvider, int burstCapacity = 5000)
    {
        _kv = kv;
        _timeProvider = timeProvider;
        _burstCapacity = burstCapacity;
    }

    public async Task<long> CheckAndConsumeTokenAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var epochSecond = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var bucketKey = CacheKeyPrefixes.RateLimitPrefix + tenantId + ":" + epochSecond.ToString(CultureInfo.InvariantCulture);

        long remaining;
        try
        {
            remaining = await _kv.EvaluateFixedWindowAsync(
                bucketKey,
                _burstCapacity,
                TimeSpan.FromSeconds(2),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            remaining = await _localFallback.EvaluateFixedWindowAsync(
                bucketKey,
                _burstCapacity,
                TimeSpan.FromSeconds(2),
                cancellationToken).ConfigureAwait(false);
        }

        if (remaining < 0)
        {
            throw Exceeded(tenantId);
        }

        return remaining;
    }

    private static DeltaBusinessException Exceeded(string tenantId) =>
        new(
            HttpStatusCode.TooManyRequests,
            "TENANT_RATE_LIMIT_EXCEEDED",
            "Rate limit exceeded for tenant: " + tenantId);
}
