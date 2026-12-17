namespace Delta.LedgerService.Domain;

public sealed class AccountBalanceEntity
{
    public string AccountId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    public string Currency { get; set; } = string.Empty;
    public long Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public decimal ApplyMovement(decimal delta, DateTimeOffset when)
    {
        Balance = decimal.Round(Balance + delta, 4, MidpointRounding.ToEven);
        UpdatedAt = when;
        Version++;
        return Balance;
    }
}

public sealed class LedgerEntryEntity
{
    public string TransactionId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string CounterpartyId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public double RiskScore { get; set; }
    public decimal ResultingBalance { get; set; }
    public DateTimeOffset CommittedAt { get; set; }
}
