using System.Net;
using Delta.BatchProcessor.Data;
using Delta.BatchProcessor.Domain;
using Delta.Common.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Quartz;

namespace Delta.BatchProcessor.Services;

public sealed class BatchJobOrchestrationService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IScheduler _scheduler;
    private readonly BatchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BatchJobOrchestrationService> _logger;

    public BatchJobOrchestrationService(
        IServiceScopeFactory scopeFactory,
        IScheduler scheduler,
        IOptions<BatchOptions> options,
        TimeProvider timeProvider,
        ILogger<BatchJobOrchestrationService> logger)
    {
        _scopeFactory = scopeFactory;
        _scheduler = scheduler;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<int> StageBulkItemsAsync(string batchId, int partitionCount, IReadOnlyList<BulkTransactionItem> items, CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        var buckets = Math.Max(1, partitionCount);
        var totalStaged = 0;

        foreach (var window in items.Chunk(Math.Max(1, _options.StagingMicroBatchSize)))
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
            foreach (var item in window)
            {
                var keySource = string.IsNullOrWhiteSpace(item.AccountId) ? item.ItemId : item.AccountId;
                var bucket = DeterministicBuckets.Bucket(keySource, buckets);
                var occurredAt = item.OccurredAt == default ? _timeProvider.GetUtcNow() : item.OccurredAt;
                db.StagingItems.Add(new BatchStagingItemEntity
                {
                    BatchId = batchId,
                    PartitionBucket = bucket,
                    ItemId = string.IsNullOrWhiteSpace(item.ItemId) ? Guid.NewGuid().ToString("D") : item.ItemId,
                    TenantId = string.IsNullOrWhiteSpace(item.TenantId) ? RequestContext.DefaultTenantId : item.TenantId,
                    AccountId = item.AccountId ?? string.Empty,
                    CounterpartyId = string.IsNullOrWhiteSpace(item.CounterpartyId) ? "unknown-counterparty" : item.CounterpartyId,
                    Amount = item.Amount,
                    Currency = string.IsNullOrWhiteSpace(item.Currency) ? "USD" : item.Currency,
                    Region = string.IsNullOrWhiteSpace(item.Region) ? "US-EAST" : item.Region,
                    RiskScore = item.RiskScore,
                    OccurredAt = occurredAt
                });
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            totalStaged += window.Length;
        }

        return totalStaged;
    }

    public async Task<BatchJobExecutionDto> LaunchJobAsync(BatchJobLaunchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var jobName = request.JobName ?? string.Empty;
        if (!BatchJobNames.All.Contains(jobName, StringComparer.Ordinal))
        {
            throw new DeltaBusinessException(
                HttpStatusCode.BadRequest,
                "UNKNOWN_BATCH_JOB",
                $"Unsupported batch job '{jobName}'. Available jobs: {string.Join(", ", BatchJobNames.All)}");
        }

        var context = RequestContextHolder.Current;
        var batchId = request.Parameter("batchId") ?? context.IdempotencyKey;

        if (jobName == BatchJobNames.BulkTransactionIngestion && request.InlineItems.Count > 0)
        {
            await StageBulkItemsAsync(batchId, request.PartitionCount, request.InlineItems, cancellationToken).ConfigureAwait(false);
        }

        var executionId = await CreateExecutionAsync(jobName, batchId, context, cancellationToken).ConfigureAwait(false);
        await ScheduleExecutionAsync(executionId, jobName, batchId, request, context, cancellationToken).ConfigureAwait(false);

        if (_options.LaunchSyncWaitMillis > 0)
        {
            var deadline = _timeProvider.GetUtcNow().AddMilliseconds(_options.LaunchSyncWaitMillis);
            while (_timeProvider.GetUtcNow() < deadline)
            {
                var current = await GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
                if (current.Status != BatchExecutionStatus.Running)
                {
                    return current;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        return await GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<BatchJobExecutionDto> LaunchScheduledJobAsync(string jobName, CancellationToken cancellationToken = default)
    {
        var context = new RequestContext(
            "scheduler-" + Guid.NewGuid().ToString("N"),
            RequestContext.DefaultTenantId,
            Guid.NewGuid().ToString("N"));
        var request = new BatchJobLaunchRequest { JobName = jobName };
        return await RequestContextHolder.CallWithAsync(
            context,
            async () =>
            {
                var batchId = context.IdempotencyKey;
                var executionId = await CreateExecutionAsync(jobName, batchId, context, cancellationToken).ConfigureAwait(false);
                await ScheduleExecutionAsync(executionId, jobName, batchId, request, context, cancellationToken).ConfigureAwait(false);
                return await GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<BatchJobExecutionDto> GetExecutionAsync(long executionId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        var execution = await db.JobExecutions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.ExecutionId == executionId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new DeltaBusinessException(
                HttpStatusCode.NotFound,
                "BATCH_EXECUTION_NOT_FOUND",
                $"No batch execution found with id: {executionId}");

        return ToDto(execution);
    }

    public async Task<IReadOnlyList<TenantSettlementSummaryDto>> GetSettlementReportsAsync(string settlementDate, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        return await db.TenantSettlementReports
            .AsNoTracking()
            .Where(report => report.SettlementDate == settlementDate)
            .OrderBy(report => report.TenantId)
            .Select(report => new TenantSettlementSummaryDto(
                report.SettlementId,
                report.SettlementDate,
                report.TenantId,
                report.SettledCount,
                report.TotalSettledVolume,
                report.AverageRiskScore,
                report.DiscrepancyCount,
                report.GeneratedAt))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<long> CountDeadLettersAsync(string batchId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        return await db.BatchDeadLetters
            .LongCountAsync(entry => entry.BatchId == batchId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task CompletePartitionAsync(long executionId, int partitionBucket, long recordsRead, long recordsWritten, long recordsSkipped, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var partition = await db.JobPartitions
            .FirstOrDefaultAsync(p => p.ExecutionId == executionId && p.PartitionBucket == partitionBucket, cancellationToken)
            .ConfigureAwait(false);
        if (partition is not null)
        {
            partition.Status = BatchPartitionStatus.Completed;
            partition.RecordsRead = recordsRead;
            partition.RecordsWritten = recordsWritten;
            partition.RecordsSkipped = recordsSkipped;
            partition.CompletedAt = _timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await FinalizeIfAllPartitionsDoneAsync(db, executionId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task FailPartitionAsync(long executionId, int partitionBucket, string errorMessage, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var partition = await db.JobPartitions
            .FirstOrDefaultAsync(p => p.ExecutionId == executionId && p.PartitionBucket == partitionBucket, cancellationToken)
            .ConfigureAwait(false);
        if (partition is not null)
        {
            partition.Status = BatchPartitionStatus.Failed;
            partition.ErrorMessage = Truncate(errorMessage, 512);
            partition.CompletedAt = _timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await FinalizeIfAllPartitionsDoneAsync(db, executionId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteSingleExecutionAsync(long executionId, long recordsRead, long recordsWritten, long recordsSkipped, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        var execution = await db.JobExecutions.FirstOrDefaultAsync(e => e.ExecutionId == executionId, cancellationToken).ConfigureAwait(false);
        if (execution is null)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        execution.RecordsRead = recordsRead;
        execution.RecordsWritten = recordsWritten;
        execution.RecordsSkipped = recordsSkipped;
        execution.PartitionsExecuted = Math.Max(1, execution.PartitionsExecuted);
        execution.Status = BatchExecutionStatus.Completed;
        execution.ExitCode = BatchExecutionStatus.Completed;
        execution.CompletedAt = now;
        execution.DurationMillis = Math.Max(0, (long)(now - execution.StartedAt).TotalMilliseconds);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task FailSingleExecutionAsync(long executionId, string errorMessage, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        var execution = await db.JobExecutions.FirstOrDefaultAsync(e => e.ExecutionId == executionId, cancellationToken).ConfigureAwait(false);
        if (execution is null)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        execution.Status = BatchExecutionStatus.Failed;
        execution.ExitCode = "FAILED";
        execution.CompletedAt = now;
        execution.DurationMillis = Math.Max(0, (long)(now - execution.StartedAt).TotalMilliseconds);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogError("Batch execution {ExecutionId} failed: {Error}", executionId, Truncate(errorMessage, 512));
    }

    private async Task<long> CreateExecutionAsync(string jobName, string batchId, RequestContext context, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
        var execution = new BatchJobExecutionEntity
        {
            JobName = jobName,
            CorrelationId = context.CorrelationId,
            TenantId = context.TenantId,
            BatchId = batchId,
            Status = BatchExecutionStatus.Running,
            ExitCode = BatchExecutionStatus.Running,
            StartedAt = _timeProvider.GetUtcNow()
        };
        db.JobExecutions.Add(execution);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return execution.ExecutionId;
    }

    private async Task ScheduleExecutionAsync(
        long executionId,
        string jobName,
        string batchId,
        BatchJobLaunchRequest request,
        RequestContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            if (jobName == BatchJobNames.BulkTransactionIngestion)
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BatchDbContext>();
                var execution = await db.JobExecutions.FirstAsync(e => e.ExecutionId == executionId, cancellationToken).ConfigureAwait(false);
                execution.PartitionsExecuted = request.PartitionCount;
                for (var bucket = 0; bucket < request.PartitionCount; bucket++)
                {
                    db.JobPartitions.Add(new BatchJobPartitionEntity
                    {
                        ExecutionId = executionId,
                        PartitionBucket = bucket,
                        Status = BatchPartitionStatus.Pending
                    });
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var group = $"batch-{executionId}";
                for (var bucket = 0; bucket < request.PartitionCount; bucket++)
                {
                    var input = new BulkPartitionInput(executionId, batchId, bucket, request.ChunkSize);
                    var options = new OneOffJobOptions
                    {
                        Name = $"bulk-{executionId}-{bucket}",
                        Group = group,
                        RequestRecovery = true
                    };
                    await _scheduler.ScheduleJob<BulkTransactionPartitionJob, BulkPartitionInput>(input, TimeSpan.Zero, options, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (jobName == BatchJobNames.DailySettlementReconciliation)
            {
                var input = new DailySettlementInput(executionId, request.SettlementDate, context.CorrelationId, context.TenantId);
                var options = new OneOffJobOptions
                {
                    Name = $"settlement-{executionId}",
                    Group = $"batch-{executionId}",
                    RequestRecovery = true
                };
                await _scheduler.ScheduleJob<DailySettlementJob, DailySettlementInput>(input, TimeSpan.Zero, options, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var cutoff = request.Parameter("cutoffEpochMillis") is { Length: > 0 } cutoffValue
                    && long.TryParse(cutoffValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedCutoff)
                        ? parsedCutoff
                        : 0L;
                var input = new OutboxHousekeepingInput(executionId, cutoff);
                var options = new OneOffJobOptions
                {
                    Name = $"housekeeping-{executionId}",
                    Group = $"batch-{executionId}",
                    RequestRecovery = true
                };
                await _scheduler.ScheduleJob<OutboxHousekeepingJob, OutboxHousekeepingInput>(input, TimeSpan.Zero, options, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new DeltaBusinessException(
                HttpStatusCode.Conflict,
                "BATCH_JOB_LAUNCH_FAILED",
                $"Failed to execute batch job {jobName}: {exception.Message}",
                exception);
        }
    }

    private async Task FinalizeIfAllPartitionsDoneAsync(BatchDbContext db, long executionId, CancellationToken cancellationToken)
    {
        var execution = await db.JobExecutions.FirstOrDefaultAsync(e => e.ExecutionId == executionId, cancellationToken).ConfigureAwait(false);
        if (execution is null)
        {
            return;
        }

        var partitions = await db.JobPartitions
            .AsNoTracking()
            .Where(p => p.ExecutionId == executionId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (partitions.Count == 0 || partitions.Any(p => p.Status is not BatchPartitionStatus.Completed and not BatchPartitionStatus.Failed))
        {
            return;
        }

        var failed = partitions.Any(p => p.Status == BatchPartitionStatus.Failed);
        var now = _timeProvider.GetUtcNow();
        execution.RecordsRead = partitions.Sum(p => p.RecordsRead);
        execution.RecordsWritten = partitions.Sum(p => p.RecordsWritten);
        execution.RecordsSkipped = partitions.Sum(p => p.RecordsSkipped);
        execution.PartitionsExecuted = partitions.Count;
        execution.Status = failed ? BatchExecutionStatus.Failed : BatchExecutionStatus.Completed;
        execution.ExitCode = failed ? "FAILED" : BatchExecutionStatus.Completed;
        execution.CompletedAt = now;
        execution.DurationMillis = Math.Max(0, (long)(now - execution.StartedAt).TotalMilliseconds);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static BatchJobExecutionDto ToDto(BatchJobExecutionEntity execution) =>
        new(
            execution.ExecutionId,
            execution.JobName,
            execution.CorrelationId,
            execution.TenantId,
            execution.Status,
            execution.ExitCode,
            execution.RecordsRead,
            execution.RecordsWritten,
            execution.RecordsSkipped,
            execution.PartitionsExecuted,
            execution.DurationMillis,
            execution.StartedAt,
            execution.CompletedAt);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
