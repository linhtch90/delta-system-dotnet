using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Delta.BatchProcessor.Data;
using Delta.BatchProcessor.Domain;
using Delta.Common.Domain;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Quartz;

namespace Delta.BatchProcessor.Services;

public sealed record BulkPartitionInput(long ExecutionId, string BatchId, int PartitionBucket, int ChunkSize);

public sealed record DailySettlementInput(long ExecutionId, string? SettlementDate, string CorrelationId, string TenantId);

public sealed record OutboxHousekeepingInput(long ExecutionId, long CutoffEpochMillis);

public sealed class BulkTransactionPartitionJob : IJob<BulkPartitionInput>
{
    private readonly IDbContextFactory<BatchDbContext> _dbFactory;
    private readonly BatchJobOrchestrationService _orchestration;
    private readonly BatchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BulkTransactionPartitionJob> _logger;
    private readonly IServiceProvider _serviceProvider;

    public BulkTransactionPartitionJob(
        IDbContextFactory<BatchDbContext> dbFactory,
        BatchJobOrchestrationService orchestration,
        IOptions<BatchOptions> options,
        TimeProvider timeProvider,
        ILogger<BulkTransactionPartitionJob> logger,
        IServiceProvider serviceProvider)
    {
        _dbFactory = dbFactory;
        _orchestration = orchestration;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    public async ValueTask Execute(IJobExecutionContext context, BulkPartitionInput input, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var partition = await db.JobPartitions
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.ExecutionId == input.ExecutionId && p.PartitionBucket == input.PartitionBucket, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Partition row missing for execution {input.ExecutionId} bucket {input.PartitionBucket}");

            var lastSeq = partition.LastSeenSeq;
            long readCount = partition.RecordsRead;
            long writtenCount = partition.RecordsWritten;
            long skippedCount = partition.RecordsSkipped;
            var pageSize = Math.Max(50, input.ChunkSize * 2);
            var exhausted = false;

            while (!exhausted)
            {
                var page = await db.StagingItems
                    .FromSqlRaw(
                        """
                        SELECT item_seq, batch_id, partition_bucket, item_id, tenant_id, account_id,
                               counterparty_id, amount, currency, region, risk_score, occurred_at
                        FROM batch_staging_items
                        WHERE batch_id = {0} AND partition_bucket = {1} AND item_seq > {2}
                        ORDER BY item_seq ASC
                        LIMIT {3}
                        """,
                        input.BatchId,
                        input.PartitionBucket,
                        lastSeq,
                        pageSize)
                    .AsNoTracking()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (page.Count == 0)
                {
                    break;
                }

                if (page.Count < pageSize)
                {
                    exhausted = true;
                }

                foreach (var chunk in page.Chunk(input.ChunkSize))
                {
                    var valid = new List<LedgerEntryDto>(chunk.Length);
                    foreach (var row in chunk)
                    {
                        readCount++;
                        try
                        {
                            valid.Add(BulkItemValidator.Validate(row));
                        }
                        catch (CorruptBatchItemException exception)
                        {
                            skippedCount++;
                            if (skippedCount > _options.SkipLimit)
                            {
                                throw new InvalidOperationException($"Skip limit exceeded for partition {input.PartitionBucket}: {skippedCount}");
                            }

                            await PersistDeadLetterAsync(exception, input.BatchId, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    lastSeq = chunk[^1].ItemSeq;
                    var chunkWritten = await WriteChunkWithRetryAsync(
                        valid,
                        lastSeq,
                        readCount,
                        writtenCount,
                        skippedCount,
                        input,
                        cancellationToken).ConfigureAwait(false);
                    writtenCount += chunkWritten;
                }
            }

            await _orchestration.CompletePartitionAsync(
                input.ExecutionId,
                input.PartitionBucket,
                readCount,
                writtenCount,
                skippedCount,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(exception, "Bulk partition job failed for execution {ExecutionId} bucket {Bucket}", input.ExecutionId, input.PartitionBucket);
            }
            await _orchestration.FailPartitionAsync(
                input.ExecutionId,
                input.PartitionBucket,
                exception.Message,
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<long> WriteChunkWithRetryAsync(
        List<LedgerEntryDto> validItems,
        long lastSeq,
        long readCount,
        long writtenCount,
        long skippedCount,
        BulkPartitionInput input,
        CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                foreach (var item in validItems)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO ledger_entries (
                            transaction_id, correlation_id, tenant_id, account_id, counterparty_id,
                            amount, currency, region, risk_score, resulting_balance, committed_at
                        ) VALUES (
                            {item.TransactionId}, {item.CorrelationId}, {item.TenantId}, {item.AccountId}, {item.CounterpartyId},
                            {item.Amount}, {item.Currency}, {item.Region}, {item.RiskScore}, {item.NewBalance}, {item.CommittedAt}
                        )
                        ON CONFLICT (transaction_id) DO UPDATE SET
                            correlation_id = excluded.correlation_id,
                            tenant_id = excluded.tenant_id,
                            account_id = excluded.account_id,
                            counterparty_id = excluded.counterparty_id,
                            amount = excluded.amount,
                            currency = excluded.currency,
                            region = excluded.region,
                            risk_score = excluded.risk_score,
                            resulting_balance = excluded.resulting_balance,
                            committed_at = excluded.committed_at
                        """, cancellationToken).ConfigureAwait(false);
                }

                var newWritten = writtenCount + validItems.Count;
                var now = _timeProvider.GetUtcNow();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE batch_job_partitions
                    SET last_seen_seq = {lastSeq},
                        records_read = {readCount},
                        records_written = {newWritten},
                        records_skipped = {skippedCount},
                        status = {BatchPartitionStatus.Running},
                        started_at = COALESCE(started_at, {now})
                    WHERE execution_id = {input.ExecutionId}
                      AND partition_bucket = {input.PartitionBucket}
                    """, cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return validItems.Count;
            }
            catch (Exception exception) when (attempt < 2 && IsRetryable(exception) && !cancellationToken.IsCancellationRequested)
            {
                attempt++;
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task PersistDeadLetterAsync(CorruptBatchItemException exception, string batchId, CancellationToken cancellationToken)
    {
        var row = exception.OffendingRow;
        var reason = exception.Message.Length > 512 ? exception.Message[..512] : exception.Message;
        var payload = DeltaJson.Serialize(new
        {
            row.ItemSeq,
            row.BatchId,
            row.PartitionBucket,
            row.ItemId,
            row.TenantId,
            row.AccountId,
            row.CounterpartyId,
            row.Amount,
            row.Currency,
            row.Region,
            row.RiskScore,
            row.OccurredAt
        });

        await using var dlqDb = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        dlqDb.BatchDeadLetters.Add(new BatchDeadLetterEntity
        {
            DlqId = Guid.NewGuid().ToString("D"),
            JobName = BatchJobNames.BulkTransactionIngestion,
            BatchId = batchId,
            ItemId = row.ItemId,
            RawPayload = payload,
            ErrorReason = reason,
            FailedAt = _timeProvider.GetUtcNow()
        });
        await dlqDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var producer = _serviceProvider.GetService<IDeltaMessageProducer>();
        if (producer is not null)
        {
            try
            {
                await producer.PublishAsync(
                    OutboxEventEntity.TopicBatchDlq,
                    row.ItemId,
                    payload,
                    "batch-" + batchId,
                    row.TenantId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception publishException) when (publishException is not OperationCanceledException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(publishException, "Deferred Kafka batch DLQ publish for itemId={ItemId}", row.ItemId);
                }
            }
        }
    }

    private static bool IsRetryable(Exception exception) =>
        exception is DbException or DbUpdateException;
}

public sealed class DailySettlementJob : IJob<DailySettlementInput>
{
    private readonly DailySettlementRunner _runner;

    public DailySettlementJob(DailySettlementRunner runner)
    {
        _runner = runner;
    }

    public ValueTask Execute(IJobExecutionContext context, DailySettlementInput input, CancellationToken cancellationToken) =>
        new(_runner.RunAsync(input.ExecutionId, input.SettlementDate, cancellationToken));
}

public sealed class OutboxHousekeepingJob : IJob<OutboxHousekeepingInput>
{
    private readonly OutboxHousekeepingRunner _runner;

    public OutboxHousekeepingJob(OutboxHousekeepingRunner runner)
    {
        _runner = runner;
    }

    public ValueTask Execute(IJobExecutionContext context, OutboxHousekeepingInput input, CancellationToken cancellationToken) =>
        new(_runner.RunAsync(input.ExecutionId, input.CutoffEpochMillis, cancellationToken));
}

public sealed class DailySettlementRecurringJob : IJob
{
    private readonly BatchJobOrchestrationService _orchestration;
    private readonly ILogger<DailySettlementRecurringJob> _logger;

    public DailySettlementRecurringJob(BatchJobOrchestrationService orchestration, ILogger<DailySettlementRecurringJob> logger)
    {
        _orchestration = orchestration;
        _logger = logger;
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var execution = await _orchestration.LaunchScheduledJobAsync(BatchJobNames.DailySettlementReconciliation, cancellationToken).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Scheduled daily settlement execution {ExecutionId}", execution.ExecutionId);
        }
    }
}

public sealed class OutboxHousekeepingRecurringJob : IJob
{
    private readonly BatchJobOrchestrationService _orchestration;
    private readonly ILogger<OutboxHousekeepingRecurringJob> _logger;

    public OutboxHousekeepingRecurringJob(BatchJobOrchestrationService orchestration, ILogger<OutboxHousekeepingRecurringJob> logger)
    {
        _orchestration = orchestration;
        _logger = logger;
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var execution = await _orchestration.LaunchScheduledJobAsync(BatchJobNames.OutboxHousekeeping, cancellationToken).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Scheduled outbox housekeeping execution {ExecutionId}", execution.ExecutionId);
        }
    }
}
