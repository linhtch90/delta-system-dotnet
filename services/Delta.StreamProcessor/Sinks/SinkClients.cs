using System.Text;
using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.StreamProcessor.Sinks;

public interface IClickHouseSinkClient
{
    Task<int> InsertMicroBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default);
}

public interface IScyllaSinkClient
{
    Task<int> WritePartitionedBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default);
}

public sealed class ClickHouseHttpSinkClient : IClickHouseSinkClient
{
    private const string CreateDatabaseDdl = "CREATE DATABASE IF NOT EXISTS delta_analytics";

    private const string CreateTableDdl = """
        CREATE TABLE IF NOT EXISTS delta_analytics.transaction_events (
            event_id String,
            transaction_id String,
            correlation_id String,
            tenant_id LowCardinality(String),
            account_id String,
            counterparty_id String,
            amount Decimal(19, 4),
            currency LowCardinality(String),
            region LowCardinality(String),
            risk_score Float64,
            resulting_balance Decimal(19, 4),
            occurred_at DateTime64(3, 'UTC')
        ) ENGINE = MergeTree
        PARTITION BY toYYYYMM(occurred_at)
        ORDER BY (tenant_id, occurred_at, transaction_id)
        """;

    private const string InsertQuery = "INSERT INTO delta_analytics.transaction_events FORMAT JSONEachRow";

    private readonly HttpClient _httpClient;
    private int _schemaInitialized;

    public ClickHouseHttpSinkClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<int> InsertMicroBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default)
    {
        if (microBatch.Count == 0)
        {
            return 0;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var builder = new StringBuilder(microBatch.Count * 256);
        foreach (var transactionEvent in microBatch)
        {
            var row = new Dictionary<string, object?>
            {
                ["event_id"] = transactionEvent.EventId,
                ["transaction_id"] = transactionEvent.TransactionId,
                ["correlation_id"] = transactionEvent.CorrelationId,
                ["tenant_id"] = transactionEvent.TenantId,
                ["account_id"] = transactionEvent.AccountId,
                ["counterparty_id"] = transactionEvent.CounterpartyId,
                ["amount"] = transactionEvent.Amount,
                ["currency"] = transactionEvent.Currency,
                ["region"] = transactionEvent.Region,
                ["risk_score"] = transactionEvent.RiskScore,
                ["resulting_balance"] = transactionEvent.ResultingBalance,
                ["occurred_at"] = transactionEvent.OccurredAt.ToUnixTimeMilliseconds()
            };
            builder.Append(DeltaJson.Serialize(row)).Append('\n');
        }

        var url = $"/?query={Uri.EscapeDataString(InsertQuery)}";
        using var content = new StringContent(builder.ToString(), Encoding.UTF8, "text/plain");
        using var response = await _httpClient.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return microBatch.Count;
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _schemaInitialized, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await ExecuteDdlAsync(CreateDatabaseDdl, cancellationToken).ConfigureAwait(false);
            await ExecuteDdlAsync(CreateTableDdl, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _schemaInitialized, 0);
            throw;
        }
    }

    private async Task ExecuteDdlAsync(string ddl, CancellationToken cancellationToken)
    {
        using var content = new StringContent(ddl, Encoding.UTF8, "text/plain");
        using var response = await _httpClient.PostAsync("/", content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
