using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.QueryService.Adapters;

public interface IClickHouseOlapQueryClient
{
    Task<AnalyticsSummaryDto> QueryTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default);
}

public sealed class ClickHouseOlapQueryClient : IClickHouseOlapQueryClient
{
    private const string TenantSummarySql = """
        SELECT
            count() AS totalTransactions,
            toString(coalesce(sum(amount), toDecimal64(0, 4))) AS totalVolume,
            coalesce(avg(risk_score), 0.0) AS averageRiskScore,
            coalesce(quantile(0.99)(risk_score), 0.0) AS p99RiskScore,
            countIf(risk_score >= 0.55) AS highRiskCount
        FROM delta_analytics.transaction_events
        WHERE tenant_id = {tenantId:String}
        FORMAT JSONEachRow
        """;

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;

    public ClickHouseOlapQueryClient(HttpClient httpClient, TimeProvider timeProvider)
    {
        _httpClient = httpClient;
        _timeProvider = timeProvider;
    }

    public async Task<AnalyticsSummaryDto> QueryTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(TenantSummarySql, Encoding.UTF8, "text/plain");
        using var response = await _httpClient.PostAsync(
            $"/?param_tenantId={Uri.EscapeDataString(tenantId)}",
            content,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new AnalyticsSummaryDto(tenantId, 0, 0m, 0, 0, 0, _timeProvider.GetUtcNow());
        }

        using var document = JsonDocument.Parse(body.Trim().Split('\n')[0]);
        var root = document.RootElement;
        var totalTransactions = root.TryGetProperty("totalTransactions", out var txElement) ? ParseLong(txElement) : 0;
        var totalVolume = root.TryGetProperty("totalVolume", out var volumeElement) ? ParseDecimal(volumeElement) : 0m;
        var averageRisk = root.TryGetProperty("averageRiskScore", out var avgElement) ? ParseDouble(avgElement) : 0d;
        var p99Risk = root.TryGetProperty("p99RiskScore", out var p99Element) ? ParseDouble(p99Element) : 0d;
        var highRisk = root.TryGetProperty("highRiskCount", out var highRiskElement) ? ParseLong(highRiskElement) : 0;

        return new AnalyticsSummaryDto(
            tenantId,
            totalTransactions,
            totalVolume,
            averageRisk,
            p99Risk,
            highRisk,
            _timeProvider.GetUtcNow());
    }

    private static long ParseLong(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? long.Parse(element.GetString() ?? "0", CultureInfo.InvariantCulture)
            : element.GetInt64();

    private static decimal ParseDecimal(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? decimal.Parse(element.GetString() ?? "0", CultureInfo.InvariantCulture)
            : element.GetDecimal();

    private static double ParseDouble(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? double.Parse(element.GetString() ?? "0", CultureInfo.InvariantCulture)
            : element.GetDouble();
}

public interface IScyllaTelemetryQueryClient
{
    Task<IReadOnlyList<ValidatedTransactionEvent>> QueryTenantDayTelemetryAsync(
        string tenantId,
        string bucketDay,
        int limit,
        CancellationToken cancellationToken = default);
}

public interface IScyllaQueryExecutor
{
    Task<IReadOnlyList<ValidatedTransactionEvent>> QueryAsync(
        string tenantId,
        string bucketDay,
        int limit,
        CancellationToken cancellationToken = default);
}

public sealed class ScyllaTelemetryQueryClient : IScyllaTelemetryQueryClient
{
    private readonly IScyllaQueryExecutor _executor;

    public ScyllaTelemetryQueryClient(IScyllaQueryExecutor executor)
    {
        _executor = executor;
    }

    public Task<IReadOnlyList<ValidatedTransactionEvent>> QueryTenantDayTelemetryAsync(
        string tenantId,
        string bucketDay,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 1000);
        return _executor.QueryAsync(tenantId, bucketDay, safeLimit, cancellationToken);
    }
}
