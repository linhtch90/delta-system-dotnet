using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.RiskEngine.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Delta.RiskEngine.Tests;

public sealed class RiskEngineTests
{
    [Fact]
    public async Task Endpoint_ApprovesLowRiskTransaction()
    {
        await using var factory = new RiskFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/risk/evaluate", new RiskEvaluationRequest
        {
            CorrelationId = "corr-1",
            TenantId = "tenant-1",
            AccountId = "acc-1",
            CounterpartyId = "cp-1",
            Amount = 100m,
            Currency = "USD",
            Region = "US-EAST",
            DeviceFingerprint = "fp-1"
        }, DeltaJson.Options);

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        Assert.Equal("APPROVED", document.RootElement.GetProperty("status").GetString());
        Assert.Equal("FAST_LANE", document.RootElement.GetProperty("routingTier").GetString());
    }

    [Fact]
    public async Task Endpoint_RejectsSanctionedRegion()
    {
        await using var factory = new RiskFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/risk/evaluate", new RiskEvaluationRequest
        {
            CorrelationId = "corr-2",
            TenantId = "tenant-1",
            AccountId = "acc-2",
            CounterpartyId = "cp-2",
            Amount = 1_100_000m,
            Currency = "USD",
            Region = "SANCTIONED_REGION",
            DeviceFingerprint = "fp-1"
        }, DeltaJson.Options);

        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("REJECTED", document.RootElement.GetProperty("status").GetString());
        Assert.Equal("HIGH_RISK_THRESHOLD_EXCEEDED", document.RootElement.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Endpoint_RequiresManualReviewForLargeAmounts()
    {
        await using var factory = new RiskFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/risk/evaluate", new RiskEvaluationRequest
        {
            CorrelationId = "corr-3",
            TenantId = "tenant-1",
            AccountId = "acc-3",
            CounterpartyId = "cp-3",
            Amount = 60_000m,
            Currency = "USD",
            Region = "US-EAST",
            DeviceFingerprint = "fp-1"
        }, DeltaJson.Options);

        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("MANUAL_REVIEW", document.RootElement.GetProperty("status").GetString());
        Assert.Equal("TIER_2_COMPLIANCE_QUEUE", document.RootElement.GetProperty("reviewQueue").GetString());
    }

    [Fact]
    public async Task Endpoint_ReturnsValidationProblemForInvalidBody()
    {
        await using var factory = new RiskFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/api/v1/risk/evaluate",
            new StringContent("""{"amount":0}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("VALIDATION_FAILED", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Service_FallsBackToManualReviewWhenCacheLoaderExceedsDeadline()
    {
        var nearCache = Substitute.For<ITwoTierNearCache>();
        nearCache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, callInfo.ArgAt<CancellationToken>(3));
                return "STANDARD_TIER";
            });
        var service = new ParallelRiskEvaluationService(nearCache, new RiskEngineOptions { DeadlineMillis = 20 });

        var decision = await service.EvaluateAsync(new RiskEvaluationRequest
        {
            CorrelationId = "c",
            TenantId = "t",
            AccountId = "a",
            CounterpartyId = "cp",
            Amount = 10m,
            Currency = "USD",
            Region = "US",
            DeviceFingerprint = "fp"
        });

        var manual = Assert.IsType<RiskDecision.ManualReviewRequired>(decision);
        Assert.Equal("TIMEOUT_FALLBACK_QUEUE", manual.ReviewQueue);
    }

    private sealed class RiskFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITwoTierNearCache>();
                services.AddSingleton<ITwoTierNearCache>(new Delta.Cache.TwoTierNearCache(
                    new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                    new InMemoryDistributedKV(),
                    subscribeInvalidation: false));
            });
        }
    }
}
