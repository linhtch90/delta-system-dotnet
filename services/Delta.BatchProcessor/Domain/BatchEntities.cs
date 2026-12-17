namespace Delta.BatchProcessor.Domain;

public static class BatchJobNames
{
    public const string BulkTransactionIngestion = "bulkTransactionIngestionJob";
    public const string DailySettlementReconciliation = "dailySettlementReconciliationJob";
    public const string OutboxHousekeeping = "outboxHousekeepingJob";

    public static readonly string[] All =
    [
        BulkTransactionIngestion,
        DailySettlementReconciliation,
        OutboxHousekeeping
    ];
}

public static class BatchExecutionStatus
{
    public const string Running = "RUNNING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
}

public static class BatchPartitionStatus
{
    public const string Pending = "PENDING";
    public const string Running = "RUNNING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
}

public sealed class BatchStagingItemEntity
{
    public long ItemSeq { get; set; }
    public string BatchId { get; set; } = string.Empty;
    public int PartitionBucket { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string CounterpartyId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public double RiskScore { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class BatchLedgerEntryEntity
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

public sealed class TenantSettlementReportEntity
{
    public string SettlementId { get; set; } = string.Empty;
    public string SettlementDate { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public long SettledCount { get; set; }
    public decimal TotalSettledVolume { get; set; }
    public double AverageRiskScore { get; set; }
    public long DiscrepancyCount { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
}

public sealed class BatchDeadLetterEntity
{
    public string DlqId { get; set; } = string.Empty;
    public string JobName { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string RawPayload { get; set; } = string.Empty;
    public string ErrorReason { get; set; } = string.Empty;
    public DateTimeOffset FailedAt { get; set; }
}

public sealed class ArchivedOutboxEventEntity
{
    public string EventId { get; set; } = string.Empty;
    public string AggregateType { get; set; } = string.Empty;
    public string AggregateId { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset ArchivedAt { get; set; }
}

public sealed class BatchJobExecutionEntity
{
    public long ExecutionId { get; set; }
    public string JobName { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string Status { get; set; } = BatchExecutionStatus.Running;
    public string ExitCode { get; set; } = BatchExecutionStatus.Running;
    public long RecordsRead { get; set; }
    public long RecordsWritten { get; set; }
    public long RecordsSkipped { get; set; }
    public int PartitionsExecuted { get; set; }
    public long DurationMillis { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class BatchJobPartitionEntity
{
    public long ExecutionId { get; set; }
    public int PartitionBucket { get; set; }
    public string Status { get; set; } = BatchPartitionStatus.Pending;
    public long RecordsRead { get; set; }
    public long RecordsWritten { get; set; }
    public long RecordsSkipped { get; set; }
    public long LastSeenSeq { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class CorruptBatchItemException : Exception
{
    public CorruptBatchItemException(BatchStagingItemEntity offendingRow, string message)
        : base(message)
    {
        OffendingRow = offendingRow;
    }

    public BatchStagingItemEntity OffendingRow { get; }
}
