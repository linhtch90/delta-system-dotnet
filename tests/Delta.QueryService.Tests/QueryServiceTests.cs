using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.QueryService.Adapters;
using Delta.QueryService.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Delta.QueryService.Tests;

public sealed class QueryServiceTests
{
    private static TwoTierNearCache CreateCache() =>
        new(new MemoryCache(new MemoryCacheOptions()), new InMemoryDistributedKV(), subscribeInvalidation: false);

    private static AnalyticsQueryService CreateService(
        ITwoTierNearCache? cache = null,
        IClickHouseOlapQueryClient? clickHouse = null,
        IScyllaTelemetryQueryClient? scylla = null,
        TimeProvider? timeProvider = null) =>
        new(cache ?? CreateCache(), clickHouse, scylla, timeProvider ?? TimeProvider.System, NullLogger<AnalyticsQueryService>.Instance);

    [Fact]
    public async Task Summary_FallsBackToSeededProjectionWhenNoClickHouse()
    {
        var service = CreateService();

        var summary = await service.GetTenantSummaryAsync("tenant-a");

        Assert.Equal("tenant-a", summary.TenantId);
        Assert.Equal(1250, summary.TotalTransactions);
        Assert.Equal(485920.50m, summary.TotalVolume);
        Assert.Equal(0.042, summary.AverageRiskScore);
        Assert.Equal(0.310, summary.P99RiskScore);
        Assert.Equal(3, summary.HighRiskCount);
    }

    [Fact]
    public async Task Summary_UsesClickHouseOnceAndCachesResult()
    {
        var clickHouse = Substitute.For<IClickHouseOlapQueryClient>();
        clickHouse.QueryTenantSummaryAsync("tenant-a", Arg.Any<CancellationToken>())
            .Returns(new AnalyticsSummaryDto("tenant-a", 12, 999m, 0.1, 0.4, 2, DateTimeOffset.UtcNow));
        var service = CreateService(clickHouse: clickHouse);

        var first = await service.GetTenantSummaryAsync("tenant-a");
        var second = await service.GetTenantSummaryAsync("tenant-a");

        Assert.Equal(12, first.TotalTransactions);
        Assert.Equal(999m, second.TotalVolume);
        await clickHouse.Received(1).QueryTenantSummaryAsync("tenant-a", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Summary_DegradesWhenClickHouseFails()
    {
        var clickHouse = Substitute.For<IClickHouseOlapQueryClient>();
        clickHouse.QueryTenantSummaryAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AnalyticsSummaryDto>(new HttpRequestException("clickhouse down")));
        var service = CreateService(clickHouse: clickHouse);

        var summary = await service.GetTenantSummaryAsync("tenant-b");

        Assert.Equal(1250, summary.TotalTransactions);
    }

    [Fact]
    public async Task Telemetry_ClampsLimitAndDefaultsToUtcToday()
    {
        var scylla = Substitute.For<IScyllaTelemetryQueryClient>();
        scylla.QueryTenantDayTelemetryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ValidatedTransactionEvent>>([]));
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero));
        var service = CreateService(scylla: scylla, timeProvider: clock);

        await service.GetTenantTelemetryAsync("tenant-a", null, 5000);
        await service.GetTenantTelemetryAsync("tenant-a", "2026-12-01", -5);

        await scylla.Received(1).QueryTenantDayTelemetryAsync("tenant-a", "2026-12-18", 5000, Arg.Any<CancellationToken>());
        await scylla.Received(1).QueryTenantDayTelemetryAsync("tenant-a", "2026-12-01", -5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScyllaTelemetryClient_ClampsLimitIntoSupportedRange()
    {
        var executor = Substitute.For<IScyllaQueryExecutor>();
        executor.QueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ValidatedTransactionEvent>>([]));
        var client = new ScyllaTelemetryQueryClient(executor);

        await client.QueryTenantDayTelemetryAsync("tenant-a", "2026-12-18", 9000);
        await client.QueryTenantDayTelemetryAsync("tenant-a", "2026-12-18", 0);

        await executor.Received(1).QueryAsync("tenant-a", "2026-12-18", 1000, Arg.Any<CancellationToken>());
        await executor.Received(1).QueryAsync("tenant-a", "2026-12-18", 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Telemetry_ReturnsEmptyWhenScyllaDisabledOrFails()
    {
        var noScylla = CreateService();
        Assert.Empty(await noScylla.GetTenantTelemetryAsync("tenant-a", "2026-12-18", 100));

        var failingScylla = Substitute.For<IScyllaTelemetryQueryClient>();
        failingScylla.QueryTenantDayTelemetryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<ValidatedTransactionEvent>>(new InvalidOperationException("scylla down")));
        var service = CreateService(scylla: failingScylla);
        Assert.Empty(await service.GetTenantTelemetryAsync("tenant-a", "2026-12-18", 100));
    }

    [Fact]
    public async Task ClickHouseClient_SendsParameterizedQueryAndParsesJsonEachRow()
    {
        string? capturedUri = null;
        string? capturedSql = null;
        var handler = new CaptureHandler(async request =>
        {
            capturedUri = request.RequestUri!.ToString();
            capturedSql = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"totalTransactions":42,"totalVolume":"12345.6700","averageRiskScore":0.123,"p99RiskScore":0.81,"highRiskCount":5}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var client = new ClickHouseOlapQueryClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8123") },
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)));

        var summary = await client.QueryTenantSummaryAsync("tenant-a");

        Assert.Contains("param_tenantId=tenant-a", capturedUri, StringComparison.Ordinal);
        Assert.Contains("delta_analytics.transaction_events", capturedSql, StringComparison.Ordinal);
        Assert.Contains("{tenantId:String}", capturedSql, StringComparison.Ordinal);
        Assert.Equal(42, summary.TotalTransactions);
        Assert.Equal(12345.6700m, summary.TotalVolume);
        Assert.Equal(0.123, summary.AverageRiskScore);
        Assert.Equal(0.81, summary.P99RiskScore);
        Assert.Equal(5, summary.HighRiskCount);
    }

    [Fact]
    public async Task Controller_SummaryAndTelemetryWorkOffline()
    {
        await using var factory = new QueryFactory();
        using var http = factory.CreateClient();

        var summaryResponse = await http.GetAsync("/api/v1/analytics/tenants/tenant-a/summary");
        var telemetryResponse = await http.GetAsync("/api/v1/analytics/tenants/tenant-a/telemetry");

        Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
        using var summaryJson = JsonDocument.Parse(await summaryResponse.Content.ReadAsStringAsync());
        Assert.Equal("tenant-a", summaryJson.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal(1250, summaryJson.RootElement.GetProperty("totalTransactions").GetInt64());

        Assert.Equal(HttpStatusCode.OK, telemetryResponse.StatusCode);
        using var telemetryJson = JsonDocument.Parse(await telemetryResponse.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, telemetryJson.RootElement.ValueKind);
        Assert.Equal(0, telemetryJson.RootElement.GetArrayLength());
    }

    [Fact]
    public void RecordProjectionUpdate_InvalidatesCache()
    {
        var cache = Substitute.For<ITwoTierNearCache>();
        var service = CreateService(cache: cache);

        service.RecordProjectionUpdate(new AnalyticsSummaryDto("tenant-a", 1, 1m, 0, 0, 0, DateTimeOffset.UtcNow));

        cache.Received(1).Invalidate(CacheKeyPrefixes.AnalyticsPrefix + "tenant-a");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class QueryFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
        }
    }
}
