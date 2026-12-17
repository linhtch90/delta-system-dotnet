using System.ComponentModel.DataAnnotations;

namespace Delta.Common.Domain;

public sealed record LedgerEntryDto(
    [Required] string TransactionId,
    [Required] string CorrelationId,
    [Required] string TenantId,
    [Required] string AccountId,
    [Required] string CounterpartyId,
    [Range(typeof(decimal), "0.01", "79228162514264337593543950335")] decimal Amount,
    [Required] string Currency,
    [Required] string Region,
    double RiskScore,
    decimal NewBalance,
    DateTimeOffset CommittedAt);

public sealed record ValidatedTransactionEvent(
    string EventId,
    string TransactionId,
    string CorrelationId,
    string TenantId,
    string AccountId,
    string CounterpartyId,
    decimal Amount,
    string Currency,
    string Region,
    double RiskScore,
    decimal ResultingBalance,
    DateTimeOffset OccurredAt);

public sealed record AnalyticsSummaryDto(
    string TenantId,
    long TotalTransactions,
    decimal TotalVolume,
    double AverageRiskScore,
    double P99RiskScore,
    long HighRiskCount,
    DateTimeOffset GeneratedAt);
