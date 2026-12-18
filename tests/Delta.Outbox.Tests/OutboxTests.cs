using Delta.Common.Domain;
using Delta.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Delta.Outbox.Tests;

public sealed class OutboxTests
{
    [Fact]
    public void Publisher_ThrowsWhenNoDatabaseTransactionIsActive()
    {
        using var dbContext = CreateSqliteContext();
        var publisher = new TransactionalOutboxPublisher();
        var outboxEvent = CreateEvent();

        var exception = Assert.Throws<InvalidOperationException>(() => publisher.Publish(outboxEvent, dbContext));

        Assert.Contains("active database transaction", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Publisher_WritesInSameTransactionAsDomainMutation()
    {
        using var dbContext = CreateSqliteContext();
        await dbContext.Database.EnsureCreatedAsync();
        var publisher = new TransactionalOutboxPublisher();
        var now = new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero);

        await using (var transaction = await dbContext.Database.BeginTransactionAsync())
        {
            publisher.Publish(CreateEvent(), dbContext);
            await dbContext.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Equal(0, await dbContext.Set<OutboxEventEntity>().CountAsync());
    }

    [Fact]
    public async Task Relay_ClaimsOnlyUnpublishedAndSinkReceivesPayload()
    {
        using var dbContext = CreateSqliteContext();
        await dbContext.Database.EnsureCreatedAsync();
        var first = CreateEvent("evt-1", "txn-1", now: new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero));
        var second = CreateEvent("evt-2", "txn-2", now: new DateTimeOffset(2026, 2, 1, 10, 0, 1, TimeSpan.Zero));
        dbContext.Set<OutboxEventEntity>().AddRange(first, second);
        await dbContext.SaveChangesAsync();

        var sink = Substitute.For<IOutboxEventSink>();
        var scopeFactory = new ScopeFactory(dbContext);
        var coordinator = new OutboxRelayCoordinator<OutboxContext>(
            scopeFactory,
            sink,
            new OutboxRelayOptions { BatchSize = 1 },
            TimeProvider.System);

        var published = await coordinator.RelayOnceAsync();

        Assert.Equal(1, published);
        await sink.Received(1).PublishAsync(Arg.Is<OutboxEventEntity>(e => e.EventId == "evt-1"), Arg.Any<CancellationToken>());
        Assert.True(first.Published);
        Assert.False(second.Published);
    }

    [Fact]
    public void Entity_ForTransaction_SerializesValidatedEvent()
    {
        var transaction = new ValidatedTransactionEvent(
            "evt-1", "txn-1", "corr-1", "tenant-a", "acc-1", "cp-1",
            10.5m, "USD", "US-EAST", 0.2, 110.5m, DateTimeOffset.UtcNow);
        var entity = OutboxEventEntity.ForTransaction(
            transaction,
            new RequestContext("corr-1", "tenant-a", "idem-1"),
            DateTimeOffset.UtcNow);

        Assert.Equal("txn-1", entity.AggregateId);
        Assert.Equal(OutboxEventEntity.TopicValidatedTransactions, entity.Topic);
        Assert.False(entity.Published);
        Assert.Equal("txn-1", entity.DeserializePayload().TransactionId);
    }

    private static OutboxEventEntity CreateEvent(string? eventId = null, string aggregateId = "txn-1", DateTimeOffset? now = null) =>
        new()
        {
            EventId = eventId ?? "evt-1",
            AggregateType = "TRANSACTION",
            AggregateId = aggregateId,
            Topic = OutboxEventEntity.TopicValidatedTransactions,
            PayloadJson = DeltaJson.Serialize(new ValidatedTransactionEvent(
                eventId ?? "evt-1", aggregateId, "corr", "tenant", "acc", "cp",
                1m, "USD", "US", 0.1, 1m, DateTimeOffset.UtcNow)),
            CorrelationId = "corr",
            TenantId = "tenant",
            Published = false,
            CreatedAt = now ?? DateTimeOffset.UtcNow
        };

    private static OutboxContext CreateSqliteContext()
    {
        var options = new DbContextOptionsBuilder<OutboxContext>()
            .UseSqlite($"Data Source=:memory:")
            .Options;
        var context = new OutboxContext(options);
        context.Database.OpenConnection();
        return context;
    }

    private sealed class OutboxContext(DbContextOptions<OutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ConfigureDeltaOutbox();
    }

    private sealed class ScopeFactory(DbContext context) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new ServiceProvider(context));

        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose() { }
        }

        private sealed class ServiceProvider(DbContext context) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType == typeof(OutboxContext) ? context : null;
        }
    }
}
