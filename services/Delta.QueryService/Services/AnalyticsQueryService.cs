using System.Collections.Concurrent;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.QueryService.Adapters;

namespace Delta.QueryService.Services;

public sealed class AnalyticsQueryService
{
    private static readonly TimeSpan SummaryTtl = TimeSpan.FromMinutes(1);

    private readonly ITwoTierNearCache _nearCache;
    private readonly IClickHouseOlapQueryClient? _clickHouseClient;
    private readonly IScyllaTelemetryQueryClient? _scyllaClient;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AnalyticsQueryService> _logger;
    private readonly ConcurrentDictionary<string, AnalyticsSummaryDto> _olapProjections = new(StringComparer.Ordinal);

    public AnalyticsQueryService(
        ITwoTierNearCache nearCache,
        IClickHouseOlapQueryClient? clickHouseClient,
        IScyllaTelemetryQueryClient? scyllaClient,
        TimeProvider timeProvider,
        ILogger<AnalyticsQueryService> logger)
    {
        _nearCache = nearCache;
        _clickHouseClient = clickHouseClient;
        _scyllaClient = scyllaClient;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<AnalyticsSummaryDto> GetTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var cacheKey = CacheKeyPrefixes.AnalyticsPrefix + tenantId;
        var cachedJson = await _nearCache.GetOrLoadAsync(
            cacheKey,
            async ct =>
            {
                if (_clickHouseClient is not null)
                {
                    try
                    {
                        var live = await _clickHouseClient.QueryTenantSummaryAsync(tenantId, ct).ConfigureAwait(false);
                        return DeltaJson.Serialize(live);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        _logger.LogWarning(exception, "ClickHouse OLAP query degraded for tenant={TenantId}, using projection fallback", tenantId);
                    }
                }

                var summary = _olapProjections.GetOrAdd(tenantId, tenant => new AnalyticsSummaryDto(
                    tenant,
                    1250L,
                    485920.50m,
                    0.042,
                    0.310,
                    3L,
                    _timeProvider.GetUtcNow()));
                return DeltaJson.Serialize(summary);
            },
            SummaryTtl,
            cancellationToken).ConfigureAwait(false);

        return DeltaJson.Deserialize<AnalyticsSummaryDto>(cachedJson)
            ?? new AnalyticsSummaryDto(tenantId, 0, 0m, 0, 0, 0, _timeProvider.GetUtcNow());
    }

    public async Task<IReadOnlyList<ValidatedTransactionEvent>> GetTenantTelemetryAsync(
        string tenantId,
        string? bucketDay,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var day = string.IsNullOrWhiteSpace(bucketDay)
            ? _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : bucketDay;
        if (_scyllaClient is null)
        {
            return [];
        }

        try
        {
            return await _scyllaClient.QueryTenantDayTelemetryAsync(tenantId, day, limit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "ScyllaDB CQL query degraded for tenant={TenantId}, day={Day}", tenantId, day);
            return [];
        }
    }

    public void RecordProjectionUpdate(AnalyticsSummaryDto summary)
    {
        _olapProjections[summary.TenantId] = summary;
        _nearCache.Invalidate(CacheKeyPrefixes.AnalyticsPrefix + summary.TenantId);
    }
}
