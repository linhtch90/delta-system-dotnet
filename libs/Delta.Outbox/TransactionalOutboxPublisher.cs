using Delta.Common.Domain;
using Microsoft.EntityFrameworkCore;

namespace Delta.Outbox;

public interface ITransactionalOutboxPublisher
{
    void Publish(OutboxEventEntity outboxEvent, DbContext dbContext);
}

public sealed class TransactionalOutboxPublisher : ITransactionalOutboxPublisher
{
    public void Publish(OutboxEventEntity outboxEvent, DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(outboxEvent);
        ArgumentNullException.ThrowIfNull(dbContext);

        if (dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Outbox events must be published within an active database transaction (MANDATORY propagation equivalent).");
        }

        dbContext.Set<OutboxEventEntity>().Add(outboxEvent);
    }
}

public static class OutboxModelBuilderExtensions
{
    public static ModelBuilder ConfigureDeltaOutbox(this ModelBuilder modelBuilder, string? tableName = "outbox_events")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return modelBuilder.Entity<OutboxEventEntity>(entity =>
        {
            entity.ToTable(tableName);
            entity.HasKey(e => e.EventId);
            entity.Property(e => e.EventId).HasColumnName("event_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.AggregateType).HasColumnName("aggregate_type").HasMaxLength(64).IsRequired();
            entity.Property(e => e.AggregateId).HasColumnName("aggregate_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Topic).HasColumnName("topic").HasMaxLength(128).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnName("payload_json").HasColumnType("text").IsRequired();
            entity.Property(e => e.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Published).HasColumnName("published").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.PublishedAt).HasColumnName("published_at");
            entity.HasIndex(e => new { e.Published, e.CreatedAt }).HasDatabaseName("idx_outbox_unpublished");
        });
    }
}
