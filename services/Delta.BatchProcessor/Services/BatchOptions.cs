using Delta.BatchProcessor.Domain;
using Delta.Common.Domain;

namespace Delta.BatchProcessor.Services;

public sealed class BatchOptions
{
    public int SkipLimit { get; set; } = 100;

    public int RetentionDays { get; set; } = 7;

    public int StagingMicroBatchSize { get; set; } = 2000;

    public int LaunchSyncWaitMillis { get; set; } = 2000;

    public int MaxParallelTenants { get; set; } = 8;

    public int EodTimeoutSeconds { get; set; } = 30;

    public bool RecurringEnabled { get; set; } = true;

    public bool QuartzPersistentEnabled { get; set; }

    public bool QuartzProvisionSchema { get; set; }

    public string QuartzConnectionString { get; set; } = string.Empty;

    public string KafkaDlqBootstrapServers { get; set; } = "localhost:9092";

    public bool KafkaDlqEnabled { get; set; }
}

public static class DeterministicBuckets
{
    public static int Bucket(string? keySource, int buckets)
    {
        var effectiveBuckets = Math.Max(1, buckets);
        if (string.IsNullOrEmpty(keySource))
        {
            return 0;
        }

        uint hash = 2166136261;
        foreach (var character in keySource)
        {
            hash ^= character;
            hash *= 16777619;
        }

        return (int)(hash % (uint)effectiveBuckets);
    }
}

public static class BulkItemValidator
{
    public const decimal MaxSingleBatchAmount = 5_000_000.00m;

    public static LedgerEntryDto Validate(BatchStagingItemEntity row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (row.Amount <= 0m)
        {
            throw new CorruptBatchItemException(row, "Amount must be strictly positive, got: " + row.Amount);
        }

        if (row.Amount > MaxSingleBatchAmount)
        {
            throw new CorruptBatchItemException(row, "Amount exceeds batch hard cap: " + row.Amount);
        }

        if (string.IsNullOrWhiteSpace(row.AccountId))
        {
            throw new CorruptBatchItemException(row, "Missing required accountId");
        }

        if (string.Equals(row.Region, "SANCTIONED_REGION", StringComparison.OrdinalIgnoreCase))
        {
            throw new CorruptBatchItemException(row, "Blocked sanctioned region: " + row.Region);
        }

        if (row.RiskScore >= 0.85)
        {
            throw new CorruptBatchItemException(row, "Risk score exceeds batch compliance threshold: " + row.RiskScore);
        }

        return new LedgerEntryDto(
            row.ItemId,
            "batch-" + row.BatchId,
            row.TenantId,
            row.AccountId,
            row.CounterpartyId,
            row.Amount,
            row.Currency,
            row.Region,
            row.RiskScore,
            row.Amount,
            row.OccurredAt);
    }
}
