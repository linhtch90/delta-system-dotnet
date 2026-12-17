using System.Net.Http.Json;
using Delta.Common.Domain;
using Delta.Observability;

namespace Delta.IngestionService.Clients;

public interface IRiskEngineClient
{
    Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default);
}

public interface ILedgerServiceClient
{
    Task<LedgerEntryDto> RecordTransactionAsync(LedgerEntryDto command, CancellationToken cancellationToken = default);
}

public sealed class HttpRiskEngineClient
{
    private readonly HttpClient _httpClient;

    public HttpRiskEngineClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "/api/v1/risk/evaluate",
            request,
            DeltaJson.Options,
            cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<RiskDecision>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Risk engine returned an empty decision.");
    }
}

public sealed class HttpLedgerServiceClient
{
    private readonly HttpClient _httpClient;

    public HttpLedgerServiceClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<LedgerEntryDto> RecordTransactionAsync(LedgerEntryDto command, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "/api/v1/ledger/entries",
            command,
            DeltaJson.Options,
            cancellationToken).ConfigureAwait(false);
        await response.EnsureDeltaSuccessAsync(cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<LedgerEntryDto>(DeltaJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Ledger service returned an empty entry.");
    }
}

public sealed class RiskEngineClient : IRiskEngineClient
{
    private readonly HttpRiskEngineClient _inner;

    public RiskEngineClient(HttpRiskEngineClient inner)
    {
        _inner = inner;
    }

    public Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default) =>
        _inner.EvaluateAsync(request, cancellationToken);
}

public sealed class LedgerServiceClient : ILedgerServiceClient
{
    private readonly HttpLedgerServiceClient _inner;

    public LedgerServiceClient(HttpLedgerServiceClient inner)
    {
        _inner = inner;
    }

    public Task<LedgerEntryDto> RecordTransactionAsync(LedgerEntryDto command, CancellationToken cancellationToken = default) =>
        _inner.RecordTransactionAsync(command, cancellationToken);
}
