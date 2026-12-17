using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Delta.BatchProcessor.Data;
using Delta.BatchProcessor.Domain;
using Delta.Cache;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Delta.BatchProcessor.Services;

public sealed class DailySettlementRunner
{
    private readonly IDbContextFactory<BatchDbContext> _dbFactory;
    private readonly BatchJobOrchestrationService _orchestration;
    private readonly ITwoTierNearCache _nearCache;
    private readonly BatchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DailySettlementRunner> _logger;

    public DailySettlementRunner(
        IDbContextFactory<BatchDbContext> dbFactory,
        BatchJobOrchestrationService orchestration,
        ITwoTierNearCache nearCache,
        IOptions<BatchOptions> options,
        TimeProvider timeProvider,
        ILogger<DailySettlementRunner> logger)
    {
        _dbFactory = dbFactory;
        _orchestration = orchestration;
        _nearCache = nearCache;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunAsync(long executionId, string? settlementDate, CancellationToken cancellationToken = default)
    {
        try
        {
            var date = string.IsNullOrWhiteSpace(settlementDate)
                ? _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : settlementDate;

            List<string> tenants;
            await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                tenants = await db.LedgerEntries
                    .AsNoTracking()
                    .Select(entry => entry.TenantId)
                    .Distinct()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (tenants.Count == 0)
            {
                await _orchestration.CompleteSingleExecutionAsync(executionId, 0, 0, 0, cancellationToken).ConfigureAwait(false);
                return;
            }

            var reports = new ConcurrentBag<TenantSettlementReportEntity>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.EodTimeoutSeconds));

            await Parallel.ForEachAsync(
                tenants,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, _options.MaxParallelTenants),
                    CancellationToken = timeout.Token
                },
                async (tenantId, token) =>
                {
                    await using var db = await _dbFactory.CreateDbContextAsync(token).ConfigureAwait(false);
                    var stats = await QueryTenantStatsAsync(db, tenantId, token).ConfigureAwait(false);
                    if (stats is null)
                    {
                        return;
                    }

                    var report = new TenantSettlementReportEntity
                    {
                        SettlementId = date + ":" + tenantId,
                        SettlementDate = date,
                        TenantId = tenantId,
                        SettledCount = stats.Count,
                        TotalSettledVolume = stats.TotalVolume,
                        AverageRiskScore = stats.AverageRisk,
                        DiscrepancyCount = stats.HighRiskCount,
                        GeneratedAt = _timeProvider.GetUtcNow()
                    };
                    await UpsertReportAsync(db, report, token).ConfigureAwait(false);
                    reports.Add(report);
                }).ConfigureAwait(false);

            foreach (var report in reports)
            {
                _nearCache.Invalidate(CacheKeyPrefixes.AnalyticsPrefix + report.TenantId);
            }

            await _orchestration.CompleteSingleExecutionAsync(executionId, 0, 0, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await _orchestration.FailSingleExecutionAsync(executionId, exception.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<TenantStats?> QueryTenantStatsAsync(BatchDbContext db, string tenantId, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(amount), 0),
                   COALESCE(AVG(risk_score), 0),
                   COALESCE(SUM(CASE WHEN risk_score >= 0.55 THEN 1 ELSE 0 END), 0)
            FROM ledger_entries
            WHERE tenant_id = @tenantId
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@tenantId";
        parameter.Value = tenantId;
        command.Parameters.Add(parameter);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new TenantStats(
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture),
            Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture));
    }

    private static async Task UpsertReportAsync(BatchDbContext db, TenantSettlementReportEntity report, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO tenant_settlement_reports (
                settlement_id, settlement_date, tenant_id, settled_count,
                total_settled_volume, average_risk_score, discrepancy_count, generated_at
            ) VALUES (
                {report.SettlementId}, {report.SettlementDate}, {report.TenantId}, {report.SettledCount},
                {report.TotalSettledVolume}, {report.AverageRiskScore}, {report.DiscrepancyCount}, {report.GeneratedAt}
            )
            ON CONFLICT (settlement_id) DO UPDATE SET
                settlement_date = excluded.settlement_date,
                tenant_id = excluded.tenant_id,
                settled_count = excluded.settled_count,
                total_settled_volume = excluded.total_settled_volume,
                average_risk_score = excluded.average_risk_score,
                discrepancy_count = excluded.discrepancy_count,
                generated_at = excluded.generated_at
            """, cancellationToken).ConfigureAwait(false);
    }

    private sealed record TenantStats(long Count, decimal TotalVolume, double AverageRisk, long HighRiskCount);
}

public sealed class OutboxHousekeepingRunner
{
    private readonly IDbContextFactory<BatchDbContext> _dbFactory;
    private readonly BatchJobOrchestrationService _orchestration;
    private readonly BatchOptions _options;
    private readonly TimeProvider _timeProvider;

    public OutboxHousekeepingRunner(
        IDbContextFactory<BatchDbContext> dbFactory,
        BatchJobOrchestrationService orchestration,
        IOptions<BatchOptions> options,
        TimeProvider timeProvider)
    {
        _dbFactory = dbFactory;
        _orchestration = orchestration;
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public async Task RunAsync(long executionId, long cutoffEpochMillis, CancellationToken cancellationToken = default)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();
            var cutoff = cutoffEpochMillis > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(cutoffEpochMillis)
                : now.AddDays(-Math.Max(1, _options.RetentionDays));

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var archived = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO archived_outbox_events (
                    event_id, aggregate_type, aggregate_id, topic, payload_json,
                    correlation_id, tenant_id, created_at, published_at, archived_at
                )
                SELECT event_id, aggregate_type, aggregate_id, topic, payload_json,
                       correlation_id, tenant_id, created_at, published_at, {now}
                FROM outbox_events
                WHERE published = TRUE
                  AND published_at IS NOT NULL
                  AND published_at <= {cutoff}
                ON CONFLICT (event_id) DO UPDATE SET archived_at = excluded.archived_at
                """, cancellationToken).ConfigureAwait(false);

            var deleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM outbox_events
                WHERE published = TRUE
                  AND published_at IS NOT NULL
                  AND published_at <= {cutoff}
                """, cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await _orchestration.CompleteSingleExecutionAsync(executionId, archived, deleted, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await _orchestration.FailSingleExecutionAsync(executionId, exception.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
