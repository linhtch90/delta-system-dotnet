using System.Diagnostics;
using Confluent.Kafka;
using Delta.Common.Domain;
using Delta.Observability;
using Delta.Outbox;
using Delta.StreamProcessor.Processing;

namespace Delta.StreamProcessor.Kafka;

public sealed class StreamConsumerOptions
{
    public bool ListenerAutoStartup { get; set; }
    public string BootstrapServers { get; set; } = "localhost:9092";
    public string Topic { get; set; } = OutboxEventEntity.TopicValidatedTransactions;
    public string GroupId { get; set; } = "delta-stream-processor-group";
    public int MicroBatchSize { get; set; } = 100;
}

public sealed class ValidatedTransactionKafkaConsumer : BackgroundService
{
    private readonly StreamConsumerOptions _options;
    private readonly ValidatedTransactionStreamProcessor _processor;
    private readonly ILogger<ValidatedTransactionKafkaConsumer> _logger;

    public ValidatedTransactionKafkaConsumer(
        StreamConsumerOptions options,
        ValidatedTransactionStreamProcessor processor,
        ILogger<ValidatedTransactionKafkaConsumer> logger)
    {
        _options = options;
        _processor = processor;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ListenerAutoStartup)
        {
            _logger.LogInformation("Kafka stream listener is disabled; set Delta:Stream:KafkaListenerAutoStartup=true to enable");
            return;
        }

        var config = new ConsumerConfig
        {
            BootstrapServers = _options.BootstrapServers,
            GroupId = _options.GroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            MaxPollIntervalMs = 300000
        };

        using var consumer = new ConsumerBuilder<string?, string>(config).Build();
        consumer.Subscribe(_options.Topic);

        var pending = new List<ConsumeResult<string?, string>>(_options.MicroBatchSize);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = consumer.Consume(TimeSpan.FromMilliseconds(250));
                if (result is not null)
                {
                    pending.Add(result);
                }

                if (pending.Count < _options.MicroBatchSize && result is not null)
                {
                    continue;
                }

                if (pending.Count == 0)
                {
                    continue;
                }

                await ProcessPendingAsync(consumer, pending, stoppingToken).ConfigureAwait(false);
            }
            catch (ConsumeException exception)
            {
                _logger.LogError(exception, "Kafka consume error: {Reason}", exception.Error.Reason);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Stream micro-batch processing failed; offsets retained for retry");
            }
        }

        try
        {
            if (pending.Count > 0)
            {
                await ProcessPendingAsync(consumer, pending, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Final stream batch flush failed");
        }

        consumer.Close();
    }

    private async Task ProcessPendingAsync(
        IConsumer<string?, string> consumer,
        List<ConsumeResult<string?, string>> pending,
        CancellationToken cancellationToken)
    {
        if (pending.Count == 0)
        {
            return;
        }

        var payloads = pending.Select(item => item.Message.Value ?? string.Empty).ToList();
        using var activity = DeltaDiagnostics.ActivitySource.StartActivity("stream.micro_batch");
        activity?.SetTag("messaging.destination.name", _options.Topic);
        activity?.SetTag("messaging.batch.message_count", payloads.Count);

        await _processor.ProcessRawBatchAsync(payloads, cancellationToken).ConfigureAwait(false);

        var last = pending[^1];
        consumer.StoreOffset(last);
        consumer.Commit(last);
        pending.Clear();
    }
}
