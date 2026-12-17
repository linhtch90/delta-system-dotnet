using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Delta.Common.Domain;

public static class DeltaJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                DeltaJsonContext.Default,
                new DefaultJsonTypeInfoResolver())
        };
        options.MakeReadOnly();
        return options;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TransactionCommand))]
[JsonSerializable(typeof(TransactionReceipt))]
[JsonSerializable(typeof(RiskEvaluationRequest))]
[JsonSerializable(typeof(RiskDecision))]
[JsonSerializable(typeof(RiskDecision.Approved))]
[JsonSerializable(typeof(RiskDecision.Rejected))]
[JsonSerializable(typeof(RiskDecision.ManualReviewRequired))]
[JsonSerializable(typeof(LedgerEntryDto))]
[JsonSerializable(typeof(ValidatedTransactionEvent))]
[JsonSerializable(typeof(AnalyticsSummaryDto))]
[JsonSerializable(typeof(BatchJobLaunchRequest))]
[JsonSerializable(typeof(BulkTransactionItem))]
[JsonSerializable(typeof(BatchJobExecutionDto))]
[JsonSerializable(typeof(TenantSettlementSummaryDto))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class DeltaJsonContext : JsonSerializerContext;
