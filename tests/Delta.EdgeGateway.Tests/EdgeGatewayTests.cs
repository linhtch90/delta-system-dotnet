using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.EdgeGateway.Clients;
using Delta.EdgeGateway.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Delta.EdgeGateway.Tests;

public sealed class EdgeGatewayTests
{
    private static TransactionCommand ValidCommand() => new()
    {
        AccountId = "acc-1",
        CounterpartyId = "cp-1",
        Amount = 100m,
        Currency = "USD",
        Region = "US-EAST",
        DeviceFingerprint = "fp-1"
    };

    [Fact]
    public async Task RouteTransaction_ReturnsAcceptedWithRateLimitHeader()
    {
        var ingestion = Substitute.For<IIngestionGatewayClient>();
        ingestion.SubmitTransactionAsync(Arg.Any<TransactionCommand>(), Arg.Any<CancellationToken>())
            .Returns(new TransactionReceipt("tx-1", "corr", "tenant-a", "acc-1", 100m, "USD",
                "APPROVED_AND_COMMITTED", 0.1, false, 5, DateTimeOffset.UtcNow));

        using var factory = new GatewayFactory(ingestion, Substitute.For<IQueryGatewayClient>(), Substitute.For<IBatchGatewayClient>());
        using var client = factory.CreateClient();

        var response = await PostTransactionAsync(client, "tenant-a");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("4999", response.Headers.GetValues("X-RateLimit-Remaining").Single());
    }

    [Fact]
    public async Task RouteTransaction_IdempotentReplayReturns200()
    {
        var ingestion = Substitute.For<IIngestionGatewayClient>();
        ingestion.SubmitTransactionAsync(Arg.Any<TransactionCommand>(), Arg.Any<CancellationToken>())
            .Returns(new TransactionReceipt("tx-1", "corr", "tenant-a", "acc-1", 100m, "USD",
                "APPROVED_AND_COMMITTED", 0.1, true, 2, DateTimeOffset.UtcNow));

        using var factory = new GatewayFactory(ingestion, Substitute.For<IQueryGatewayClient>(), Substitute.For<IBatchGatewayClient>());
        using var client = factory.CreateClient();

        var response = await PostTransactionAsync(client, "tenant-a");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task RateLimit_ExceededReturns429Problem()
    {
        var ingestion = Substitute.For<IIngestionGatewayClient>();
        using var factory = new GatewayFactory(ingestion, Substitute.For<IQueryGatewayClient>(), Substitute.For<IBatchGatewayClient>(), burstCapacity: 1);
        using var client = factory.CreateClient();

        var first = await PostTransactionAsync(client, "tenant-b");
        var second = await PostTransactionAsync(client, "tenant-b");

        Assert.NotEqual(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        using var document = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal("TENANT_RATE_LIMIT_EXCEEDED", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task RouteAnalyticsSummary_ReturnsSummary()
    {
        var query = Substitute.For<IQueryGatewayClient>();
        query.GetTenantSummaryAsync("tenant-a", Arg.Any<CancellationToken>())
            .Returns(new AnalyticsSummaryDto("tenant-a", 10, 100m, 0.2, 0.5, 1, DateTimeOffset.UtcNow));

        using var factory = new GatewayFactory(Substitute.For<IIngestionGatewayClient>(), query, Substitute.For<IBatchGatewayClient>());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/tenants/tenant-a/summary");
        request.Headers.Add("X-Tenant-Id", "tenant-a");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("tenant-a", document.RootElement.GetProperty("tenantId").GetString());
        await query.Received(1).GetTenantSummaryAsync("tenant-a", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RouteBatchLaunch_MapsPendingTo202AndCompletedTo200()
    {
        var batch = Substitute.For<IBatchGatewayClient>();
        batch.LaunchBatchJobAsync(Arg.Any<BatchJobLaunchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BatchJobExecutionDto(1, "bulkTransactionIngestionJob", "c", "t", "RUNNING", "RUNNING", 0, 0, 0, 0, 0, DateTimeOffset.UtcNow, null));
        batch.GetBatchExecutionAsync(1, Arg.Any<CancellationToken>())
            .Returns(new BatchJobExecutionDto(1, "bulkTransactionIngestionJob", "c", "t", "COMPLETED", "COMPLETED", 1, 1, 0, 1, 5,
                DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow));

        using var factory = new GatewayFactory(Substitute.For<IIngestionGatewayClient>(), Substitute.For<IQueryGatewayClient>(), batch);
        using var client = factory.CreateClient();

        var launch = await PostBatchLaunchAsync(client, "tenant-a");
        var execution = await client.GetAsync("/api/v1/batch/executions/1", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Accepted, launch.StatusCode);
        Assert.Equal(HttpStatusCode.OK, execution.StatusCode);
    }

    [Fact]
    public async Task DownstreamProblem_IsForwardedWithOriginalStatus()
    {
        var ingestion = Substitute.For<IIngestionGatewayClient>();
        ingestion.SubmitTransactionAsync(Arg.Any<TransactionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<TransactionReceipt>(
                new DownstreamProblemException(409, "DUPLICATE_IN_FLIGHT_REQUEST", "already running", "DUPLICATE_IN_FLIGHT_REQUEST")));

        using var factory = new GatewayFactory(ingestion, Substitute.For<IQueryGatewayClient>(), Substitute.For<IBatchGatewayClient>());
        using var client = factory.CreateClient();

        var response = await PostTransactionAsync(client, "tenant-a");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("DUPLICATE_IN_FLIGHT_REQUEST", document.RootElement.GetProperty("title").GetString());
    }

    private static Task<HttpResponseMessage> PostTransactionAsync(HttpClient client, string tenantId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transactions")
        {
            Content = JsonContent.Create(ValidCommand(), options: DeltaJson.Options)
        };
        request.Headers.Add("X-Tenant-Id", tenantId);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostBatchLaunchAsync(HttpClient client, string tenantId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/batch/jobs/launch")
        {
            Content = JsonContent.Create(new BatchJobLaunchRequest { JobName = "bulkTransactionIngestionJob" }, options: DeltaJson.Options)
        };
        request.Headers.Add("X-Tenant-Id", tenantId);
        return client.SendAsync(request);
    }

    private sealed class FrozenTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class GatewayFactory : WebApplicationFactory<Program>
    {
        private readonly IIngestionGatewayClient _ingestion;
        private readonly IQueryGatewayClient _query;
        private readonly IBatchGatewayClient _batch;
        private readonly int _burstCapacity;

        public GatewayFactory(
            IIngestionGatewayClient ingestion,
            IQueryGatewayClient query,
            IBatchGatewayClient batch,
            int burstCapacity = 5000)
        {
            _ingestion = ingestion;
            _query = query;
            _batch = batch;
            _burstCapacity = burstCapacity;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IIngestionGatewayClient>();
                services.AddSingleton(_ingestion);
                services.RemoveAll<IQueryGatewayClient>();
                services.AddSingleton(_query);
                services.RemoveAll<IBatchGatewayClient>();
                services.AddSingleton(_batch);
                services.RemoveAll<TenantTokenBucketRateLimiter>();
                services.AddSingleton(provider => new TenantTokenBucketRateLimiter(
                    provider.GetRequiredService<IDistributedKV>(),
                    new FrozenTimeProvider(),
                    _burstCapacity));
            });
        }
    }
}
