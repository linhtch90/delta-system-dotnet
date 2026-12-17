using System.Diagnostics;
using System.Net;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.IngestionService.Clients;
using Delta.Observability;

namespace Delta.IngestionService.UseCases;

public sealed class IngestionOrchestrationUseCase
{
    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromHours(24);

    private readonly IIdempotencyService _idempotencyService;
    private readonly IRiskEngineClient _riskEngineClient;
    private readonly ILedgerServiceClient _ledgerServiceClient;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IngestionOrchestrationUseCase> _logger;

    public IngestionOrchestrationUseCase(
        IIdempotencyService idempotencyService,
        IRiskEngineClient riskEngineClient,
        ILedgerServiceClient ledgerServiceClient,
        TimeProvider timeProvider,
        ILogger<IngestionOrchestrationUseCase> logger)
    {
        _idempotencyService = idempotencyService;
        _riskEngineClient = riskEngineClient;
        _ledgerServiceClient = ledgerServiceClient;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<TransactionReceipt> ProcessTransactionAsync(TransactionCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var stopwatch = Stopwatch.StartNew();
        var context = RequestContextHolder.Current;

        var lookup = await _idempotencyService.LookupAsync(context.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (lookup.State == IdempotencyLookup.IdempotencyState.Completed && lookup.ResponseJson is not null)
        {
            var cached = IdempotencyResponse.Deserialize<TransactionReceipt>(lookup.ResponseJson)
                ?? throw new InvalidOperationException("Cached receipt cannot be deserialized.");
            return cached with
            {
                IdempotentReplay = true,
                ProcessingMillis = stopwatch.ElapsedMilliseconds
            };
        }

        if (lookup.State == IdempotencyLookup.IdempotencyState.InProgress)
        {
            throw new DeltaBusinessException(
                HttpStatusCode.Conflict,
                "DUPLICATE_IN_FLIGHT_REQUEST",
                "A request with the same Idempotency-Key is currently in progress: " + context.IdempotencyKey);
        }

        var lockToken = await _idempotencyService.TryAcquireAsync(context.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(lockToken))
        {
            throw new DeltaBusinessException(
                HttpStatusCode.Conflict,
                "DUPLICATE_IN_FLIGHT_REQUEST",
                "A request with the same Idempotency-Key is currently in progress: " + context.IdempotencyKey);
        }

        try
        {
            var receipt = await ExecuteProtectedFastPathAsync(command, context, stopwatch, cancellationToken).ConfigureAwait(false);
            await _idempotencyService.CompleteAsync(
                context.IdempotencyKey,
                lockToken,
                IdempotencyResponse.Serialize(receipt),
                IdempotencyTtl,
                CancellationToken.None).ConfigureAwait(false);
            return receipt;
        }
        catch
        {
            await _idempotencyService.ReleaseAsync(context.IdempotencyKey, lockToken, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<TransactionReceipt> ExecuteProtectedFastPathAsync(
        TransactionCommand command,
        RequestContext context,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var riskRequest = new RiskEvaluationRequest
        {
            CorrelationId = context.CorrelationId,
            TenantId = context.TenantId,
            AccountId = command.AccountId,
            CounterpartyId = command.CounterpartyId,
            Amount = command.Amount,
            Currency = command.Currency,
            Region = command.Region,
            DeviceFingerprint = command.DeviceFingerprint
        };

        var decision = await _riskEngineClient.EvaluateAsync(riskRequest, cancellationToken).ConfigureAwait(false);
        return await MapDecisionAsync(decision, command, context, stopwatch, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransactionReceipt> MapDecisionAsync(
        RiskDecision decision,
        TransactionCommand command,
        RequestContext context,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        switch (decision)
        {
            case RiskDecision.Approved approved:
                {
                    var committed = await _ledgerServiceClient.RecordTransactionAsync(
                        new LedgerEntryDto(
                            Guid.NewGuid().ToString("D"),
                            context.CorrelationId,
                            context.TenantId,
                            command.AccountId!,
                            command.CounterpartyId!,
                            command.Amount,
                            command.Currency!,
                            command.Region!,
                            approved.RiskScore,
                            0m,
                            _timeProvider.GetUtcNow()),
                        cancellationToken).ConfigureAwait(false);

                    return new TransactionReceipt(
                        committed.TransactionId,
                        context.CorrelationId,
                        context.TenantId,
                        command.AccountId!,
                        command.Amount,
                        command.Currency!,
                        "APPROVED_AND_COMMITTED",
                        approved.RiskScore,
                        false,
                        stopwatch.ElapsedMilliseconds,
                        committed.CommittedAt);
                }
            case RiskDecision.ManualReviewRequired manual:
                return new TransactionReceipt(
                    Guid.NewGuid().ToString("D"),
                    context.CorrelationId,
                    context.TenantId,
                    command.AccountId!,
                    command.Amount,
                    command.Currency!,
                    "QUEUED_FOR_MANUAL_REVIEW:" + manual.ReviewQueue,
                    manual.RiskScore,
                    false,
                    stopwatch.ElapsedMilliseconds,
                    _timeProvider.GetUtcNow());
            case RiskDecision.Rejected rejected:
                throw new DeltaBusinessException(
                    HttpStatusCode.UnprocessableEntity,
                    "RISK_REJECTED_" + rejected.ReasonCode,
                    rejected.Description);
            default:
                throw new DeltaBusinessException(
                    HttpStatusCode.InternalServerError,
                    "UNKNOWN_RISK_DECISION",
                    "Risk engine returned an unsupported decision.", null);
        }
    }
}
