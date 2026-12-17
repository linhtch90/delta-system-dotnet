using Cassandra;
using Delta.Common.Domain;
using CassidySession = Cassandra.ISession;

namespace Delta.QueryService.Adapters;

public sealed class CqlSessionTelemetryQueryExecutor : IScyllaQueryExecutor, IDisposable
{
    private const string QueryPartitionCql = """
        SELECT transaction_id, correlation_id, tenant_id, account_id, counterparty_id,
               amount, currency, region, risk_score, occurred_at
        FROM delta_telemetry.events_by_tenant_day
        WHERE tenant_id = ? AND bucket_day = ?
        LIMIT ?
        """;

    private readonly CassidySession _session;
    private readonly PreparedStatement _queryStatement;

    public CqlSessionTelemetryQueryExecutor(CassidySession session)
    {
        _session = session;
        _queryStatement = session.Prepare(QueryPartitionCql);
    }

    public async Task<IReadOnlyList<ValidatedTransactionEvent>> QueryAsync(
        string tenantId,
        string bucketDay,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var bound = _queryStatement.Bind(tenantId, bucketDay, limit);
        var rows = await _session.ExecuteAsync(bound).ConfigureAwait(false);
        var results = new List<ValidatedTransactionEvent>();
        foreach (var row in rows)
        {
            var transactionId = row.GetValue<string>("transaction_id");
            results.Add(new ValidatedTransactionEvent(
                transactionId,
                transactionId,
                row.GetValue<string>("correlation_id"),
                row.GetValue<string>("tenant_id"),
                row.GetValue<string>("account_id"),
                row.GetValue<string>("counterparty_id"),
                row.GetValue<decimal>("amount"),
                row.GetValue<string>("currency"),
                row.GetValue<string>("region"),
                row.GetValue<double>("risk_score"),
                0m,
                row.GetValue<DateTimeOffset>("occurred_at")));
        }

        return results;
    }

    public void Dispose() => _session.Dispose();
}
