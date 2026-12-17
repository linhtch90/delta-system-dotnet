using Delta.BatchProcessor.Domain;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Delta.BatchProcessor.Data;

public sealed class BatchDbContext : DbContext
{
    private readonly string _connectionString;

    public BatchDbContext(DbContextOptions<BatchDbContext> options, IConfiguration configuration) : base(options)
    {
        _connectionString = configuration.GetConnectionString("Batch")
            ?? configuration["POSTGRES_BATCH_URL"]
            ?? "Data Source=delta_batch.db;Cache=Shared";
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        if (!optionsBuilder.IsConfigured)
        {
            if (_connectionString.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)
                || _connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase)
                || _connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase))
            {
                optionsBuilder.UseNpgsql(_connectionString);
            }
            else
            {
                optionsBuilder.UseSqlite(_connectionString);
            }
        }
    }

    public DbSet<BatchStagingItemEntity> StagingItems => Set<BatchStagingItemEntity>();

    public DbSet<BatchLedgerEntryEntity> LedgerEntries => Set<BatchLedgerEntryEntity>();

    public DbSet<TenantSettlementReportEntity> TenantSettlementReports => Set<TenantSettlementReportEntity>();

    public DbSet<BatchDeadLetterEntity> BatchDeadLetters => Set<BatchDeadLetterEntity>();

    public DbSet<ArchivedOutboxEventEntity> ArchivedOutboxEvents => Set<ArchivedOutboxEventEntity>();

    public DbSet<BatchJobExecutionEntity> JobExecutions => Set<BatchJobExecutionEntity>();

    public DbSet<BatchJobPartitionEntity> JobPartitions => Set<BatchJobPartitionEntity>();

    public DbSet<OutboxEventEntity> OutboxEvents => Set<OutboxEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<BatchStagingItemEntity>(entity =>
        {
            entity.ToTable("batch_staging_items");
            entity.HasKey(e => e.ItemSeq);
            entity.Property(e => e.ItemSeq).HasColumnName("item_seq").ValueGeneratedOnAdd();
            entity.Property(e => e.BatchId).HasColumnName("batch_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.PartitionBucket).HasColumnName("partition_bucket").IsRequired();
            entity.Property(e => e.ItemId).HasColumnName("item_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.AccountId).HasColumnName("account_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.CounterpartyId).HasColumnName("counterparty_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Amount).HasColumnName("amount").HasPrecision(19, 4).IsRequired();
            entity.Property(e => e.Currency).HasColumnName("currency").HasMaxLength(12).IsRequired();
            entity.Property(e => e.Region).HasColumnName("region").HasMaxLength(32).IsRequired();
            entity.Property(e => e.RiskScore).HasColumnName("risk_score").IsRequired();
            entity.Property(e => e.OccurredAt).HasColumnName("occurred_at").IsRequired();
            entity.HasIndex(e => new { e.BatchId, e.PartitionBucket, e.ItemSeq }).HasDatabaseName("idx_staging_keyset_seek");
        });

        modelBuilder.Entity<BatchLedgerEntryEntity>(entity =>
        {
            entity.ToTable("ledger_entries");
            entity.HasKey(e => e.TransactionId);
            entity.Property(e => e.TransactionId).HasColumnName("transaction_id").HasMaxLength(64);
            entity.Property(e => e.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.AccountId).HasColumnName("account_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.CounterpartyId).HasColumnName("counterparty_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Amount).HasColumnName("amount").HasPrecision(19, 4).IsRequired();
            entity.Property(e => e.Currency).HasColumnName("currency").HasMaxLength(12).IsRequired();
            entity.Property(e => e.Region).HasColumnName("region").HasMaxLength(32).IsRequired();
            entity.Property(e => e.RiskScore).HasColumnName("risk_score").IsRequired();
            entity.Property(e => e.ResultingBalance).HasColumnName("resulting_balance").HasPrecision(19, 4).IsRequired();
            entity.Property(e => e.CommittedAt).HasColumnName("committed_at").IsRequired();
            entity.HasIndex(e => new { e.TenantId, e.CommittedAt }).HasDatabaseName("idx_batch_ledger_tenant_committed");
        });

        modelBuilder.Entity<TenantSettlementReportEntity>(entity =>
        {
            entity.ToTable("tenant_settlement_reports");
            entity.HasKey(e => e.SettlementId);
            entity.Property(e => e.SettlementId).HasColumnName("settlement_id").HasMaxLength(64);
            entity.Property(e => e.SettlementDate).HasColumnName("settlement_date").HasMaxLength(16).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.SettledCount).HasColumnName("settled_count").IsRequired();
            entity.Property(e => e.TotalSettledVolume).HasColumnName("total_settled_volume").HasPrecision(19, 4).IsRequired();
            entity.Property(e => e.AverageRiskScore).HasColumnName("average_risk_score").IsRequired();
            entity.Property(e => e.DiscrepancyCount).HasColumnName("discrepancy_count").IsRequired();
            entity.Property(e => e.GeneratedAt).HasColumnName("generated_at").IsRequired();
            entity.HasIndex(e => new { e.SettlementDate, e.TenantId }).HasDatabaseName("idx_settlement_date_tenant");
        });

        modelBuilder.Entity<BatchDeadLetterEntity>(entity =>
        {
            entity.ToTable("batch_dead_letters");
            entity.HasKey(e => e.DlqId);
            entity.Property(e => e.DlqId).HasColumnName("dlq_id").HasMaxLength(64);
            entity.Property(e => e.JobName).HasColumnName("job_name").HasMaxLength(64).IsRequired();
            entity.Property(e => e.BatchId).HasColumnName("batch_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.ItemId).HasColumnName("item_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.RawPayload).HasColumnName("raw_payload").HasColumnType("text").IsRequired();
            entity.Property(e => e.ErrorReason).HasColumnName("error_reason").HasMaxLength(512).IsRequired();
            entity.Property(e => e.FailedAt).HasColumnName("failed_at").IsRequired();
        });

        modelBuilder.Entity<ArchivedOutboxEventEntity>(entity =>
        {
            entity.ToTable("archived_outbox_events");
            entity.HasKey(e => e.EventId);
            entity.Property(e => e.EventId).HasColumnName("event_id").HasMaxLength(64);
            entity.Property(e => e.AggregateType).HasColumnName("aggregate_type").HasMaxLength(64).IsRequired();
            entity.Property(e => e.AggregateId).HasColumnName("aggregate_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Topic).HasColumnName("topic").HasMaxLength(128).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnName("payload_json").HasColumnType("text").IsRequired();
            entity.Property(e => e.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.PublishedAt).HasColumnName("published_at");
            entity.Property(e => e.ArchivedAt).HasColumnName("archived_at").IsRequired();
        });

        modelBuilder.Entity<BatchJobExecutionEntity>(entity =>
        {
            entity.ToTable("batch_job_executions");
            entity.HasKey(e => e.ExecutionId);
            entity.Property(e => e.ExecutionId).HasColumnName("execution_id").ValueGeneratedOnAdd();
            entity.Property(e => e.JobName).HasColumnName("job_name").HasMaxLength(64).IsRequired();
            entity.Property(e => e.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.BatchId).HasColumnName("batch_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(e => e.ExitCode).HasColumnName("exit_code").HasMaxLength(32).IsRequired();
            entity.Property(e => e.RecordsRead).HasColumnName("records_read").IsRequired();
            entity.Property(e => e.RecordsWritten).HasColumnName("records_written").IsRequired();
            entity.Property(e => e.RecordsSkipped).HasColumnName("records_skipped").IsRequired();
            entity.Property(e => e.PartitionsExecuted).HasColumnName("partitions_executed").IsRequired();
            entity.Property(e => e.DurationMillis).HasColumnName("duration_millis").IsRequired();
            entity.Property(e => e.StartedAt).HasColumnName("started_at").IsRequired();
            entity.Property(e => e.CompletedAt).HasColumnName("completed_at");
        });

        modelBuilder.Entity<BatchJobPartitionEntity>(entity =>
        {
            entity.ToTable("batch_job_partitions");
            entity.HasKey(e => new { e.ExecutionId, e.PartitionBucket });
            entity.Property(e => e.ExecutionId).HasColumnName("execution_id");
            entity.Property(e => e.PartitionBucket).HasColumnName("partition_bucket");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(e => e.RecordsRead).HasColumnName("records_read").IsRequired();
            entity.Property(e => e.RecordsWritten).HasColumnName("records_written").IsRequired();
            entity.Property(e => e.RecordsSkipped).HasColumnName("records_skipped").IsRequired();
            entity.Property(e => e.LastSeenSeq).HasColumnName("last_seen_seq").IsRequired();
            entity.Property(e => e.StartedAt).HasColumnName("started_at");
            entity.Property(e => e.CompletedAt).HasColumnName("completed_at");
            entity.Property(e => e.ErrorMessage).HasColumnName("error_message").HasMaxLength(512);
        });

        modelBuilder.ConfigureDeltaOutbox();
    }
}
