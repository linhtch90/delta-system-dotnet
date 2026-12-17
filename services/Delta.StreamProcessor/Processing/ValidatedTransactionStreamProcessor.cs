using System.Collections.Concurrent;
using System.Text.Json;
using Delta.Common.Domain;
using Delta.Outbox;
using Delta.StreamProcessor.Sinks;

namespace Delta.StreamProcessor.Processing;

public sealed class ValidatedTransactionStreamProcessor
{
    public const string DlqTopic = OutboxEventEntity.TopicDlq;

    private readonly PolyglotAnalyticsSink _polyglotSink;
    private readonly IDeltaMessageProducer? _producer;
    private readonly int _microBatchWindowSize;
    private readonly ILogger<ValidatedTransactionStreamProcessor> _logger;
    private readonly ConcurrentQueue<string> _dlqBuffer = new();

    public ValidatedTransactionStreamProcessor(
        PolyglotAnalyticsSink polyglotSink,
        IDeltaMessageProducer? producer,
        int microBatchWindowSize,
        ILogger<ValidatedTransactionStreamProcessor> logger)
    {
        _polyglotSink = polyglotSink;
        _producer = producer;
        _microBatchWindowSize = Math.Max(1, microBatchWindowSize);
        _logger = logger;
    }

    public async Task<int> ProcessRawBatchAsync(IReadOnlyList<string> rawJsonPayloads, CancellationToken cancellationToken = default)
    {
        var validEvents = new List<ValidatedTransactionEvent>(rawJsonPayloads.Count);
        foreach (var rawJson in rawJsonPayloads)
        {
            try
            {
                var transactionEvent = DeltaJson.Deserialize<ValidatedTransactionEvent>(rawJson);
                if (transactionEvent is null
                    || string.IsNullOrWhiteSpace(transactionEvent.TransactionId)
                    || string.IsNullOrWhiteSpace(transactionEvent.TenantId))
                {
                    throw new JsonException("Missing required transactionId or tenantId.");
                }

                validEvents.Add(transactionEvent);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                await RouteToDeadLetterQueueAsync(rawJson, exception, cancellationToken).ConfigureAwait(false);
            }
        }

        if (validEvents.Count == 0)
        {
            return 0;
        }

        var processedCount = 0;
        foreach (var microBatch in validEvents.Chunk(_microBatchWindowSize))
        {
            await FanOutMicroBatchInParallelAsync(microBatch, cancellationToken).ConfigureAwait(false);
            processedCount += microBatch.Length;
        }

        return processedCount;
    }

    public IReadOnlyList<string> DlqBuffer => _dlqBuffer.ToArray();

    private async Task FanOutMicroBatchInParallelAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await Task.WhenAll(
                _polyglotSink.WriteScyllaTimeSeriesBatchAsync(microBatch, deadline.Token),
                _polyglotSink.WriteClickHouseOlapBatchAsync(microBatch, deadline.Token),
                Task.Run(() => _polyglotSink.UpdateRedisAndInvalidateProjections(microBatch), deadline.Token))
                .WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Failed parallel polyglot sink write: deadline exceeded.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed parallel polyglot sink write: " + exception.Message, exception);
        }
    }

    private async Task RouteToDeadLetterQueueAsync(string rawPayload, Exception cause, CancellationToken cancellationToken)
    {
        _logger.LogWarning(cause, "Routing poison-pill message to {DlqTopic}: {Message}", DlqTopic, cause.Message);
        _dlqBuffer.Enqueue(rawPayload);

        if (_producer is not null)
        {
            try
            {
                await _producer.PublishAsync(
                    DlqTopic,
                    "poison-pill",
                    rawPayload,
                    RequestContext.SystemCorrelationId,
                    RequestContext.DefaultTenantId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "DLQ broker publish deferred: {Message}", exception.Message);
            }
        }
    }
}
