using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Delta.Common.Domain;

public sealed record TransactionCommand
{
    [Required(ErrorMessage = "accountId is required")]
    [StringLength(64)]
    public string? AccountId { get; init; }

    [Required(ErrorMessage = "counterpartyId is required")]
    [StringLength(64)]
    public string? CounterpartyId { get; init; }

    [Range(typeof(decimal), "0.01", "79228162514264337593543950335", ErrorMessage = "amount must be strictly positive")]
    public decimal Amount { get; init; }

    [Required(ErrorMessage = "currency is required")]
    [StringLength(12, MinimumLength = 3)]
    public string? Currency { get; init; }

    [Required(ErrorMessage = "region is required")]
    [StringLength(32)]
    public string? Region { get; init; }

    [StringLength(128)]
    public string? DeviceFingerprint { get; init; }

    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record TransactionReceipt(
    string TransactionId,
    string CorrelationId,
    string TenantId,
    string AccountId,
    decimal Amount,
    string Currency,
    string Status,
    double RiskScore,
    bool IdempotentReplay,
    long ProcessingMillis,
    DateTimeOffset ProcessedAt);
