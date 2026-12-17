using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.Outbox;

public sealed class OutboxEventEntity
{
    public const string AggregateTypeTransaction = "TRANSACTION";
    public const string TopicValidatedTransactions = "delta.transactions.validated";
    public const string TopicDlq = "delta.dlq";
    public const string TopicBatchDlq = "delta.batch.dlq";

    public string EventId { get; set; } = string.Empty;
    public string AggregateType { get; set; } = string.Empty;
    public string AggregateId { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public bool Published { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }

    public static OutboxEventEntity ForTransaction(ValidatedTransactionEvent transaction, RequestContext context, DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(context);
        return new OutboxEventEntity
        {
            EventId = Guid.NewGuid().ToString("D"),
            AggregateType = AggregateTypeTransaction,
            AggregateId = transaction.TransactionId,
            Topic = TopicValidatedTransactions,
            PayloadJson = DeltaJson.Serialize(transaction),
            CorrelationId = transaction.CorrelationId,
            TenantId = transaction.TenantId,
            Published = false,
            CreatedAt = createdAt
        };
    }

    public void MarkPublished(DateTimeOffset when)
    {
        Published = true;
        PublishedAt = when;
    }

    public ValidatedTransactionEvent DeserializePayload() =>
        DeltaJson.Deserialize<ValidatedTransactionEvent>(PayloadJson)
        ?? throw new InvalidOperationException("Outbox payload cannot be deserialized.");
}
