using System.Collections.Concurrent;
using System.Globalization;
using Delta.Cache;
using Delta.Common.Domain;

namespace Delta.StreamProcessor.Sinks;

public sealed class PolyglotAnalyticsSink
{
    private readonly ITwoTierNearCache _nearCache;
    private readonly IScyllaSinkClient? _scyllaClient;
    private readonly IClickHouseSinkClient? _clickHouseClient;
    private readonly ILogger<PolyglotAnalyticsSink> _logger;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ValidatedTransactionEvent>> _scyllaTimeSeriesPartitions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _clickHouseTenantTxCounts = new(StringComparer.Ordinal);

    public PolyglotAnalyticsSink(
        ITwoTierNearCache nearCache,
        IScyllaSinkClient? scyllaClient,
        IClickHouseSinkClient? clickHouseClient,
        ILogger<PolyglotAnalyticsSink> logger)
    {
        _nearCache = nearCache;
        _scyllaClient = scyllaClient;
        _clickHouseClient = clickHouseClient;
        _logger = logger;
    }

    public async Task<int> WriteScyllaTimeSeriesBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default)
    {
        if (_scyllaClient is not null)
        {
            try
            {
                return await _scyllaClient.WritePartitionedBatchAsync(microBatch, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "ScyllaDB CQL write degraded, recording in local buffer");
            }
        }

        foreach (var transactionEvent in microBatch)
        {
            var bucketDay = transactionEvent.OccurredAt.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var partitionKey = transactionEvent.TenantId + ":" + bucketDay;
            var queue = _scyllaTimeSeriesPartitions.GetOrAdd(partitionKey, _ => new ConcurrentQueue<ValidatedTransactionEvent>());
            queue.Enqueue(transactionEvent);
        }

        return microBatch.Count;
    }

    public async Task<int> WriteClickHouseOlapBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default)
    {
        if (_clickHouseClient is not null)
        {
            try
            {
                return await _clickHouseClient.InsertMicroBatchAsync(microBatch, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "ClickHouse HTTP insert degraded, recording in local counter");
            }
        }

        foreach (var transactionEvent in microBatch)
        {
            _clickHouseTenantTxCounts.AddOrUpdate(transactionEvent.TenantId, 1, (_, existing) => existing + 1);
        }

        return microBatch.Count;
    }

    public int UpdateRedisAndInvalidateProjections(IReadOnlyList<ValidatedTransactionEvent> microBatch)
    {
        foreach (var tenantId in microBatch.Select(e => e.TenantId).Distinct(StringComparer.Ordinal))
        {
            _nearCache.Invalidate(CacheKeyPrefixes.AnalyticsPrefix + tenantId);
        }

        return microBatch.Count;
    }

    public long GetClickHouseCountForTenant(string tenantId) =>
        _clickHouseTenantTxCounts.TryGetValue(tenantId, out var count) ? count : 0L;

    public IReadOnlyList<ValidatedTransactionEvent> GetScyllaPartition(string tenantId, string bucketDay) =>
        _scyllaTimeSeriesPartitions.TryGetValue(tenantId + ":" + bucketDay, out var queue)
            ? queue.ToArray()
            : [];
}
