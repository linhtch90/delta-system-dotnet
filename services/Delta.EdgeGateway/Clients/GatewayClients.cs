using System.Net.Http.Json;
using Delta.Common.Domain;
using Delta.Observability;

namespace Delta.EdgeGateway.Clients;

public interface IIngestionGatewayClient
{
    Task<TransactionReceipt> SubmitTransactionAsync(TransactionCommand command, CancellationToken cancellationToken = default);
}

public interface IQueryGatewayClient
{
    Task<AnalyticsSummaryDto> GetTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default);
}

public interface IBatchGatewayClient
{
    Task<BatchJobExecutionDto> LaunchBatchJobAsync(BatchJobLaunchRequest request, CancellationToken cancellationToken = default);
    Task<BatchJobExecutionDto> GetBatchExecutionAsync(long executionId, CancellationToken cancellationToken = default);
}

public sealed class HttpIngestionGatewayClient
{
    private readonly HttpClient _httpClient;

    public HttpIngestionGatewayClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<TransactionReceipt> SubmitTransactionAsync(TransactionCommand command, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync("/api/v1/transactions", command, DeltaJson.Options, cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<TransactionReceipt>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Ingestion service returned an empty receipt.");
    }
}

public sealed class HttpQueryGatewayClient
{
    private readonly HttpClient _httpClient;

    public HttpQueryGatewayClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<AnalyticsSummaryDto> GetTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"/api/v1/analytics/tenants/{Uri.EscapeDataString(tenantId)}/summary",
            cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<AnalyticsSummaryDto>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Query service returned an empty summary.");
    }
}

public sealed class HttpBatchGatewayClient
{
    private readonly HttpClient _httpClient;

    public HttpBatchGatewayClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<BatchJobExecutionDto> LaunchBatchJobAsync(BatchJobLaunchRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync("/api/v1/batch/jobs/launch", request, DeltaJson.Options, cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<BatchJobExecutionDto>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Batch processor returned an empty execution.");
    }

    public async Task<BatchJobExecutionDto> GetBatchExecutionAsync(long executionId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"/api/v1/batch/executions/{executionId}", cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<BatchJobExecutionDto>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Batch processor returned an empty execution.");
    }
}

public sealed class IngestionGatewayClient : IIngestionGatewayClient
{
    private readonly HttpIngestionGatewayClient _inner;

    public IngestionGatewayClient(HttpIngestionGatewayClient inner) => _inner = inner;

    public Task<TransactionReceipt> SubmitTransactionAsync(TransactionCommand command, CancellationToken cancellationToken = default) =>
        _inner.SubmitTransactionAsync(command, cancellationToken);
}

public sealed class QueryGatewayClient : IQueryGatewayClient
{
    private readonly HttpQueryGatewayClient _inner;

    public QueryGatewayClient(HttpQueryGatewayClient inner) => _inner = inner;

    public Task<AnalyticsSummaryDto> GetTenantSummaryAsync(string tenantId, CancellationToken cancellationToken = default) =>
        _inner.GetTenantSummaryAsync(tenantId, cancellationToken);
}

public sealed class BatchGatewayClient : IBatchGatewayClient
{
    private readonly HttpBatchGatewayClient _inner;

    public BatchGatewayClient(HttpBatchGatewayClient inner) => _inner = inner;

    public Task<BatchJobExecutionDto> LaunchBatchJobAsync(BatchJobLaunchRequest request, CancellationToken cancellationToken = default) =>
        _inner.LaunchBatchJobAsync(request, cancellationToken);

    public Task<BatchJobExecutionDto> GetBatchExecutionAsync(long executionId, CancellationToken cancellationToken = default) =>
        _inner.GetBatchExecutionAsync(executionId, cancellationToken);
}
