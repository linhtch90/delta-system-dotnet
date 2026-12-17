using Delta.LedgerService.Domain;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Delta.LedgerService.Data;

public sealed class LedgerDbContext : DbContext
{
    public LedgerDbContext(DbContextOptions<LedgerDbContext> options) : base(options)
    {
    }

    public DbSet<AccountBalanceEntity> AccountBalances => Set<AccountBalanceEntity>();

    public DbSet<LedgerEntryEntity> LedgerEntries => Set<LedgerEntryEntity>();

    public DbSet<OutboxEventEntity> OutboxEvents => Set<OutboxEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AccountBalanceEntity>(entity =>
        {
            entity.ToTable("account_balances");
            entity.HasKey(e => e.AccountId);
            entity.Property(e => e.AccountId).HasColumnName("account_id").HasMaxLength(64);
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Balance).HasColumnName("balance").HasPrecision(19, 4).IsRequired();
            entity.Property(e => e.Currency).HasColumnName("currency").HasMaxLength(12).IsRequired();
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        });

        modelBuilder.Entity<LedgerEntryEntity>(entity =>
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
            entity.HasIndex(e => new { e.TenantId, e.AccountId, e.CommittedAt }).HasDatabaseName("idx_ledger_tenant_account");
        });

        modelBuilder.ConfigureDeltaOutbox();
    }
}
