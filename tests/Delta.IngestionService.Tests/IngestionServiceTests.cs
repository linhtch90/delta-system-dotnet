using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.IngestionService.Clients;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Delta.IngestionService.Tests;

public sealed class IngestionServiceTests
{
    private static TransactionCommand ValidCommand() => new()
    {
        AccountId = "acc-1",
        CounterpartyId = "cp-1",
        Amount = 100m,
        Currency = "USD",
        Region = "US-EAST",
        DeviceFingerprint = "fp-1",
        Metadata = new Dictionary<string, string> { ["channel"] = "test" }
    };

    [Fact]
    public async Task ApprovedTransaction_ReturnsAcceptedReceipt()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        var ledger = Substitute.For<ILedgerServiceClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RiskDecision.Approved(0.1, "FAST_LANE", 10));
        ledger.RecordTransactionAsync(Arg.Any<LedgerEntryDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var command = call.ArgAt<LedgerEntryDto>(0);
                return new LedgerEntryDto(command.TransactionId, command.CorrelationId, command.TenantId, command.AccountId,
                    command.CounterpartyId, command.Amount, command.Currency, command.Region, command.RiskScore,
                    100m, DateTimeOffset.UtcNow);
            });

        using var factory = new IngestionFactory(risk, ledger);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, "idem-1");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("APPROVED_AND_COMMITTED", document.RootElement.GetProperty("status").GetString());
        Assert.False(document.RootElement.GetProperty("idempotentReplay").GetBoolean());
    }

    [Fact]
    public async Task ManualReview_ReturnsQueuedReceiptWithoutCallingLedger()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        var ledger = Substitute.For<ILedgerServiceClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RiskDecision.ManualReviewRequired(0.6, "TIER_2_COMPLIANCE_QUEUE", "review", 10));

        using var factory = new IngestionFactory(risk, ledger);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, "idem-manual");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("QUEUED_FOR_MANUAL_REVIEW:TIER_2_COMPLIANCE_QUEUE", document.RootElement.GetProperty("status").GetString());
        await ledger.DidNotReceive().RecordTransactionAsync(Arg.Any<LedgerEntryDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RejectedTransaction_ReturnsUnprocessableProblem()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        var ledger = Substitute.For<ILedgerServiceClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RiskDecision.Rejected(0.95, "HIGH_RISK_THRESHOLD_EXCEEDED", "blocked", 10));

        using var factory = new IngestionFactory(risk, ledger);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, "idem-reject");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RISK_REJECTED_HIGH_RISK_THRESHOLD_EXCEEDED", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task SameIdempotencyKey_ReplaysCachedReceiptWith200()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        var ledger = Substitute.For<ILedgerServiceClient>();
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RiskDecision.Approved(0.1, "FAST_LANE", 10));
        ledger.RecordTransactionAsync(Arg.Any<LedgerEntryDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var command = call.ArgAt<LedgerEntryDto>(0);
                return new LedgerEntryDto(command.TransactionId, command.CorrelationId, command.TenantId, command.AccountId,
                    command.CounterpartyId, command.Amount, command.Currency, command.Region, command.RiskScore,
                    100m, DateTimeOffset.UtcNow);
            });

        using var factory = new IngestionFactory(risk, ledger);
        using var client = factory.CreateClient();

        var first = await PostAsync(client, "idem-replay");
        var second = await PostAsync(client, "idem-replay");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var document = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("idempotentReplay").GetBoolean());
        await risk.Received(1).EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InFlightDuplicate_ReturnsConflict()
    {
        var risk = Substitute.For<IRiskEngineClient>();
        var ledger = Substitute.For<ILedgerServiceClient>();
        var gate = new TaskCompletionSource<RiskDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        risk.EvaluateAsync(Arg.Any<RiskEvaluationRequest>(), Arg.Any<CancellationToken>()).Returns(gate.Task);

        using var factory = new IngestionFactory(risk, ledger);
        using var client = factory.CreateClient();

        var firstTask = PostAsync(client, "idem-conflict");
        await WaitUntilInFlightAsync(factory);
        var second = await PostAsync(client, "idem-conflict");
        gate.SetResult(new RiskDecision.Rejected(0.9, "X", "y", 1));

        var first = await firstTask;
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, first.StatusCode);
    }

    [Fact]
    public async Task MissingBodyFields_ReturnValidationProblem()
    {
        using var factory = new IngestionFactory(Substitute.For<IRiskEngineClient>(), Substitute.For<ILedgerServiceClient>());
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/api/v1/transactions",
            new StringContent("""{"accountId":"a"}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("VALIDATION_FAILED", document.RootElement.GetProperty("title").GetString());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transactions")
        {
            Content = JsonContent.Create(ValidCommand(), options: DeltaJson.Options)
        };
        request.Headers.Add("X-Tenant-Id", "tenant-1");
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static async Task WaitUntilInFlightAsync(IngestionFactory factory)
    {
        for (var i = 0; i < 100; i++)
        {
            var lookup = await factory.Idempotency.LookupAsync("idem-conflict");
            if (lookup.State == IdempotencyLookup.IdempotencyState.InProgress)
            {
                return;
            }

            await Task.Delay(10);
        }
    }

    private sealed class IngestionFactory : WebApplicationFactory<Program>
    {
        private readonly IRiskEngineClient _risk;
        private readonly ILedgerServiceClient _ledger;

        public InProcessIdempotencyService Idempotency { get; } = new();

        public IngestionFactory(IRiskEngineClient risk, ILedgerServiceClient ledger)
        {
            _risk = risk;
            _ledger = ledger;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IRiskEngineClient>();
                services.AddSingleton(_risk);
                services.RemoveAll<ILedgerServiceClient>();
                services.AddSingleton(_ledger);
                services.RemoveAll<IIdempotencyService>();
                services.AddSingleton<IIdempotencyService>(Idempotency);
            });
        }
    }
}
