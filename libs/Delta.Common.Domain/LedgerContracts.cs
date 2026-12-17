using System.ComponentModel.DataAnnotations;

namespace Delta.Common.Domain;

public sealed record LedgerEntryDto(
    [property: Required] string TransactionId,
    [property: Required] string CorrelationId,
    [property: Required] string TenantId,
    [property: Required] string AccountId,
    [property: Required] string CounterpartyId,
    [property: Range(typeof(decimal), "0.01", "79228162514264337593543950335")] decimal Amount,
    [property: Required] string Currency,
    [property: Required] string Region,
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
