using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.Common.Domain.Tests;

public sealed class DeltaJsonTests
{
    [Fact]
    public void RiskDecision_RoundTripsWithStatusDiscriminator()
    {
        RiskDecision decision = new RiskDecision.Approved(0.12, "FAST_LANE", 145);

        var json = JsonSerializer.Serialize(decision, DeltaJson.Options);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("APPROVED", root.GetProperty("status").GetString());
        Assert.Equal(0.12, root.GetProperty("riskScore").GetDouble());
        Assert.Equal("FAST_LANE", root.GetProperty("routingTier").GetString());
        Assert.Equal(145, root.GetProperty("evaluationMicros").GetInt64());

        var roundTripped = JsonSerializer.Deserialize<RiskDecision>(json, DeltaJson.Options);
        var approved = Assert.IsType<RiskDecision.Approved>(roundTripped);
        Assert.Equal("FAST_LANE", approved.RoutingTier);
    }

    [Fact]
    public void RiskDecision_ManualReview_RoundTrips()
    {
        RiskDecision decision = new RiskDecision.ManualReviewRequired(0.6, "TIMEOUT_FALLBACK_QUEUE", "deadline", 50000);

        var json = JsonSerializer.Serialize(decision, DeltaJson.Options);
        var roundTripped = JsonSerializer.Deserialize<RiskDecision>(json, DeltaJson.Options);

        var manual = Assert.IsType<RiskDecision.ManualReviewRequired>(roundTripped);
        Assert.Equal("TIMEOUT_FALLBACK_QUEUE", manual.ReviewQueue);
    }

    [Fact]
    public void BatchJobLaunchRequest_NormalizesDefaultValues()
    {
        var request = new BatchJobLaunchRequest
        {
            JobName = "bulkTransactionIngestionJob",
            PartitionCount = 0,
            ChunkSize = 0,
            InlineItems = null!,
            Parameters = null!
        };

        Assert.Equal(8, request.PartitionCount);
        Assert.Equal(1000, request.ChunkSize);
        Assert.Empty(request.InlineItems);
        Assert.Empty(request.Parameters);
    }

    [Fact]
    public void TransactionCommand_RequiresCoreFields()
    {
        var command = new TransactionCommand();
        var results = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(command, new ValidationContext(command), results, validateAllProperties: true);

        Assert.False(valid);
        Assert.Contains(results, result => result.MemberNames.Contains(nameof(TransactionCommand.AccountId)));
        Assert.Contains(results, result => result.MemberNames.Contains(nameof(TransactionCommand.Amount)));
    }
}
