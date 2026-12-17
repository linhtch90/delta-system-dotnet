using Delta.Common.Domain;
using Delta.LedgerService.Data;
using Delta.Outbox;

namespace Delta.LedgerService.Data;

public static class LedgerDatabaseInitializer
{
    public static async Task EnsureReadyAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        using var scope = services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
        await dbContext.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed class LedgerOutboxSink : IOutboxEventSink
{
    private readonly IDeltaMessageProducer _producer;

    public LedgerOutboxSink(IDeltaMessageProducer producer)
    {
        _producer = producer;
    }

    public Task PublishAsync(OutboxEventEntity outboxEvent, CancellationToken cancellationToken) =>
        _producer.PublishAsync(
            outboxEvent.Topic,
            outboxEvent.AggregateId,
            outboxEvent.PayloadJson,
            outboxEvent.CorrelationId,
            outboxEvent.TenantId,
            cancellationToken);
}

public static class LedgerJson
{
    public static string Serialize<T>(T value) => DeltaJson.Serialize(value);
}
