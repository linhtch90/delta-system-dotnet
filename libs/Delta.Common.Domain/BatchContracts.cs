using System.ComponentModel.DataAnnotations;

namespace Delta.Common.Domain;

public sealed record BulkTransactionItem(
    string? ItemId,
    string? TenantId,
    string? AccountId,
    string? CounterpartyId,
    decimal Amount,
    string? Currency,
    string? Region,
    double RiskScore,
    DateTimeOffset OccurredAt);

public sealed record BatchJobLaunchRequest
{
    private readonly int _partitionCount = 8;
    private readonly int _chunkSize = 1000;
    private readonly IReadOnlyList<BulkTransactionItem> _inlineItems = [];
    private readonly IReadOnlyDictionary<string, string> _parameters = new Dictionary<string, string>();

    [Required(ErrorMessage = "jobName is required")]
    public string? JobName { get; init; }

    public string? SettlementDate { get; init; }

    [Range(1, 64, ErrorMessage = "partitionCount must be >= 1")]
    public int PartitionCount
    {
        get => _partitionCount;
        init => _partitionCount = value <= 0 ? 8 : value;
    }

    [Range(10, 10000, ErrorMessage = "chunkSize must be >= 10")]
    public int ChunkSize
    {
        get => _chunkSize;
        init => _chunkSize = value <= 0 ? 1000 : value;
    }

    public IReadOnlyList<BulkTransactionItem> InlineItems
    {
        get => _inlineItems;
        init => _inlineItems = value is null ? [] : value.ToArray();
    }

    public IReadOnlyDictionary<string, string> Parameters
    {
        get => _parameters;
        init => _parameters = value is null
            ? new Dictionary<string, string>()
            : value.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    public string? Parameter(string key) =>
        Parameters.TryGetValue(key, out var value) ? value : null;
}

public sealed record BatchJobExecutionDto(
    long ExecutionId,
    string JobName,
    string CorrelationId,
    string TenantId,
    string Status,
    string ExitCode,
    long RecordsRead,
    long RecordsWritten,
    long RecordsSkipped,
    int PartitionsExecuted,
    long DurationMillis,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record TenantSettlementSummaryDto(
    string SettlementId,
    string SettlementDate,
    string TenantId,
    long SettledCount,
    decimal TotalSettledVolume,
    double AverageRiskScore,
    long DiscrepancyCount,
    DateTimeOffset GeneratedAt);
