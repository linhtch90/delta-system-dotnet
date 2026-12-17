using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Delta.Common.Domain;

public static class DeltaJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, Options);

    public static JsonSerializerOptions CreateOptions()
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

public static class RiskDecisionJson
{
    public static void AddDiscriminator(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type != typeof(RiskDecision))
        {
            return;
        }

        typeInfo.PolymorphismOptions = new JsonPolymorphismOptions
        {
            TypeDiscriminatorPropertyName = "status",
            IgnoreUnrecognizedTypeDiscriminators = false,
            UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
            DerivedTypes =
            {
                new JsonDerivedType(typeof(RiskDecision.Approved), "APPROVED"),
                new JsonDerivedType(typeof(RiskDecision.Rejected), "REJECTED"),
                new JsonDerivedType(typeof(RiskDecision.ManualReviewRequired), "MANUAL_REVIEW")
            }
        };
    }
}
