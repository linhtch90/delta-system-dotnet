using Confluent.Kafka;
using Delta.Common.Domain;

namespace Delta.Outbox;

public sealed class KafkaProducerOptions
{
    public string BootstrapServers { get; set; } = "localhost:9092";

    public string ClientId { get; set; } = "delta-outbox-relay";

    public int MessageTimeoutMs { get; set; } = 5000;

    public int DeliveryTimeoutMs { get; set; } = 10000;
}

public interface IDeltaMessageProducer
{
    Task PublishAsync(string topic, string key, string payload, string correlationId, string tenantId, CancellationToken cancellationToken);
    void Flush(TimeSpan timeout);
}

public sealed class KafkaDeltaMessageProducer : IDeltaMessageProducer, IDisposable
{
    private readonly IProducer<string?, string> _producer;

    public KafkaDeltaMessageProducer(KafkaProducerOptions options)
    {
        var config = new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = options.ClientId,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageTimeoutMs = options.MessageTimeoutMs,
            LingerMs = 5
        };
        _producer = new ProducerBuilder<string?, string>(config).Build();
    }

    public async Task PublishAsync(string topic, string key, string payload, string correlationId, string tenantId, CancellationToken cancellationToken)
    {
        var message = new Message<string?, string>
        {
            Key = key,
            Value = payload,
            Headers = new Headers
            {
                { RequestContextHolder.HeaderCorrelationId, System.Text.Encoding.UTF8.GetBytes(correlationId) },
                { RequestContextHolder.HeaderTenantId, System.Text.Encoding.UTF8.GetBytes(tenantId) }
            }
        };
        var result = await _producer.ProduceAsync(topic, message, cancellationToken).ConfigureAwait(false);
        if (result.Status == PersistenceStatus.NotPersisted)
        {
            throw new InvalidOperationException($"Kafka message was not persisted to topic {topic}.");
        }
    }

    public void Flush(TimeSpan timeout) => _producer.Flush(timeout);

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(2));
        _producer.Dispose();
    }
}

public sealed class KafkaOutboxSink : IOutboxEventSink
{
    private readonly IDeltaMessageProducer _producer;

    public KafkaOutboxSink(IDeltaMessageProducer producer)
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
