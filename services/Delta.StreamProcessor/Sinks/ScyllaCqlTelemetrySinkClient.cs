using System.Globalization;
using Cassandra;
using Delta.Common.Domain;
using CassandraSession = Cassandra.ISession;

namespace Delta.StreamProcessor.Sinks;

public interface IScyllaBatchExecutor
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);
    Task ExecuteBatchAsync(IReadOnlyList<ValidatedTransactionEvent> partitionEvents, string bucketDay, CancellationToken cancellationToken = default);
}

public sealed class CqlSessionScyllaBatchExecutor : IScyllaBatchExecutor, IDisposable
{
    private const string CreateKeyspaceCql = """
        CREATE KEYSPACE IF NOT EXISTS delta_telemetry
        WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1}
        """;

    private const string CreateTableCql = """
        CREATE TABLE IF NOT EXISTS delta_telemetry.events_by_tenant_day (
            tenant_id text,
            bucket_day text,
            occurred_at timestamp,
            transaction_id text,
            correlation_id text,
            account_id text,
            counterparty_id text,
            amount decimal,
            currency text,
            region text,
            risk_score double,
            PRIMARY KEY ((tenant_id, bucket_day), occurred_at, transaction_id)
        ) WITH CLUSTERING ORDER BY (occurred_at DESC, transaction_id ASC)
        """;

    private const string InsertEventCql = """
        INSERT INTO delta_telemetry.events_by_tenant_day (
            tenant_id, bucket_day, occurred_at, transaction_id, correlation_id,
            account_id, counterparty_id, amount, currency, region, risk_score
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """;

    private readonly CassandraSession _session;
    private readonly PreparedStatement _insertStatement;
    private int _schemaInitialized;

    public CqlSessionScyllaBatchExecutor(CassandraSession session)
    {
        _session = session;
        _insertStatement = session.Prepare(InsertEventCql);
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _schemaInitialized, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await _session.ExecuteAsync(new SimpleStatement(CreateKeyspaceCql)).ConfigureAwait(false);
            await _session.ExecuteAsync(new SimpleStatement(CreateTableCql)).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _schemaInitialized, 0);
            throw;
        }
    }

    public async Task ExecuteBatchAsync(IReadOnlyList<ValidatedTransactionEvent> partitionEvents, string bucketDay, CancellationToken cancellationToken = default)
    {
        var batch = new BatchStatement();
        foreach (var transactionEvent in partitionEvents)
        {
            var bound = _insertStatement.Bind(
                transactionEvent.TenantId,
                bucketDay,
                transactionEvent.OccurredAt.UtcDateTime,
                transactionEvent.TransactionId,
                transactionEvent.CorrelationId,
                transactionEvent.AccountId,
                transactionEvent.CounterpartyId,
                transactionEvent.Amount,
                transactionEvent.Currency,
                transactionEvent.Region,
                transactionEvent.RiskScore);
            batch.Add(bound);
        }

        await _session.ExecuteAsync(batch).ConfigureAwait(false);
    }

    public void Dispose() => _session.Dispose();
}

public sealed class ScyllaCqlTelemetrySinkClient : IScyllaSinkClient
{
    private readonly IScyllaBatchExecutor _executor;

    public ScyllaCqlTelemetrySinkClient(IScyllaBatchExecutor executor)
    {
        _executor = executor;
    }

    public async Task<int> WritePartitionedBatchAsync(IReadOnlyList<ValidatedTransactionEvent> microBatch, CancellationToken cancellationToken = default)
    {
        if (microBatch.Count == 0)
        {
            return 0;
        }

        await _executor.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var byPartition = microBatch
            .GroupBy(ev => (ev.TenantId, BucketDay: ev.OccurredAt.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            .ToList();

        foreach (var partition in byPartition)
        {
            await _executor.ExecuteBatchAsync(
                partition.ToList(),
                partition.Key.BucketDay,
                cancellationToken).ConfigureAwait(false);
        }

        return microBatch.Count;
    }
}
