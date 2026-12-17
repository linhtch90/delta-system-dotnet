using System.Collections.Concurrent;
using System.Diagnostics;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.Observability;

namespace Delta.RiskEngine.Services;

public sealed class RiskEngineOptions
{
    public long DeadlineMillis { get; set; } = 50;
}

public sealed class ParallelRiskEvaluationService
{
    private static readonly decimal HardLimit = 1_000_000.00m;
    private static readonly decimal ReviewThreshold = 50_000.00m;
    private static readonly decimal AnomalyAmountThreshold = 25_000.00m;
    private const double VelocityLimit = 500_000d;
    private const double VelocityDivisor = 1_000_000d;

    private readonly ITwoTierNearCache _nearCache;
    private readonly long _deadlineMillis;
    private readonly ConcurrentDictionary<string, double> _localVelocityCounters = new(StringComparer.Ordinal);

    public ParallelRiskEvaluationService(ITwoTierNearCache nearCache, RiskEngineOptions? options = null)
    {
        _nearCache = nearCache;
        _deadlineMillis = (options ?? new RiskEngineOptions()).DeadlineMillis;
    }

    public async Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, _deadlineMillis)));

        try
        {
            var velocityTask = EvaluateAccountVelocityAsync(request, deadline.Token);
            var ruleTask = EvaluateTenantRulesAsync(request, deadline.Token);
            var anomalyTask = Task.FromResult(EvaluateAnomalyHeuristics(request));

            await Task.WhenAll(velocityTask, ruleTask, anomalyTask).WaitAsync(deadline.Token).ConfigureAwait(false);

            var combinedScore = Math.Min(
                1.0,
                (velocityTask.Result * 0.35) + (ruleTask.Result * 0.35) + (anomalyTask.Result * 0.30));
            var micros = ElapsedMicros(stopwatch);

            if (request.Amount > HardLimit || combinedScore >= 0.85)
            {
                return new RiskDecision.Rejected(
                    combinedScore,
                    "HIGH_RISK_THRESHOLD_EXCEEDED",
                    "Transaction blocked by real-time risk policy",
                    micros);
            }

            if (request.Amount > ReviewThreshold || combinedScore >= 0.55)
            {
                return new RiskDecision.ManualReviewRequired(
                    combinedScore,
                    "TIER_2_COMPLIANCE_QUEUE",
                    "Amount or risk score exceeds automated fast-lane threshold",
                    micros);
            }

            return new RiskDecision.Approved(combinedScore, "FAST_LANE", micros);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RiskDecision.ManualReviewRequired(
                0.60,
                "TIMEOUT_FALLBACK_QUEUE",
                "Risk evaluation interrupted or timed out",
                ElapsedMicros(stopwatch));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new RiskDecision.ManualReviewRequired(
                0.65,
                "DEGRADED_FALLBACK_QUEUE",
                "Fallback triggered: " + exception.Message,
                ElapsedMicros(stopwatch));
        }
    }

    private Task<double> EvaluateAccountVelocityAsync(RiskEvaluationRequest request, CancellationToken cancellationToken)
    {
        var key = $"delta:velocity:{request.TenantId}:{request.AccountId}";
        var currentVolume = _localVelocityCounters.AddOrUpdate(
            key,
            _ => (double)request.Amount,
            (_, existing) => existing + (double)request.Amount);

        return Task.FromResult(currentVolume > VelocityLimit ? 0.90 : Math.Min(0.50, currentVolume / VelocityDivisor));
    }

    private async Task<double> EvaluateTenantRulesAsync(RiskEvaluationRequest request, CancellationToken cancellationToken)
    {
        var ruleKey = CacheKeyPrefixes.RiskPrefix + "rules:tenant:" + request.TenantId;
        var ruleConfig = await _nearCache.GetOrLoadAsync(
            ruleKey,
            _ => Task.FromResult("STANDARD_TIER"),
            TimeSpan.FromMinutes(5),
            cancellationToken).ConfigureAwait(false);

        if (string.Equals(ruleConfig, "RESTRICTED_TIER", StringComparison.Ordinal))
        {
            return 0.95;
        }

        return string.Equals(request.Region, "SANCTIONED_REGION", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.05;
    }

    private static double EvaluateAnomalyHeuristics(RiskEvaluationRequest request)
    {
        var score = 0.02;
        if (string.IsNullOrWhiteSpace(request.DeviceFingerprint))
        {
            score += 0.25;
        }

        if (request.Amount > AnomalyAmountThreshold)
        {
            score += 0.35;
        }

        if (string.Equals(request.Region, "SANCTIONED_REGION", StringComparison.OrdinalIgnoreCase))
        {
            score += 0.35;
        }

        return Math.Min(1.0, score);
    }

    private static long ElapsedMicros(Stopwatch stopwatch) => stopwatch.Elapsed.Ticks / 10;
}
