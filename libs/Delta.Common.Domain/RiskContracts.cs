using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Delta.Common.Domain;

public sealed record RiskEvaluationRequest
{
    [Required(ErrorMessage = "correlationId is required")]
    public string? CorrelationId { get; init; }

    [Required(ErrorMessage = "tenantId is required")]
    public string? TenantId { get; init; }

    [Required(ErrorMessage = "accountId is required")]
    public string? AccountId { get; init; }

    [Required(ErrorMessage = "counterpartyId is required")]
    public string? CounterpartyId { get; init; }

    [Range(typeof(decimal), "0.01", "79228162514264337593543950335", ErrorMessage = "amount must be strictly positive")]
    public decimal Amount { get; init; }

    [Required(ErrorMessage = "currency is required")]
    public string? Currency { get; init; }

    [Required(ErrorMessage = "region is required")]
    public string? Region { get; init; }

    public string? DeviceFingerprint { get; init; }
}

[JsonConverter(typeof(RiskDecisionJsonConverterFactory))]
public abstract record RiskDecision
{
    [JsonConverter(typeof(RiskDecisionJsonConverterFactory))]
    public sealed record Approved(double RiskScore, string RoutingTier, long EvaluationMicros) : RiskDecision;

    [JsonConverter(typeof(RiskDecisionJsonConverterFactory))]
    public sealed record Rejected(double RiskScore, string ReasonCode, string Description, long EvaluationMicros) : RiskDecision;

    [JsonConverter(typeof(RiskDecisionJsonConverterFactory))]
    public sealed record ManualReviewRequired(double RiskScore, string ReviewQueue, string Reason, long EvaluationMicros) : RiskDecision;
}
