using System.Net.Http;
using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace Delta.Observability;

public sealed class DeltaHttpResilienceOptions
{
    public bool EnableRetry { get; init; }

    public int MaxRetryAttempts { get; init; } = 2;

    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromMilliseconds(750);

    public TimeSpan TotalRequestTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public double CircuitBreakerFailureRatio { get; init; } = 0.5;

    public int CircuitBreakerMinimumThroughput { get; init; } = 5;

    public TimeSpan CircuitBreakerSamplingDuration { get; init; } = TimeSpan.FromSeconds(10);

    public int ConcurrencyLimit { get; init; } = 500;
}

public static class DeltaResilienceExtensions
{
    public static IHttpClientBuilder AddDeltaResilience(this IHttpClientBuilder builder, DeltaHttpResilienceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var settings = options ?? new DeltaHttpResilienceOptions();

        builder.AddStandardResilienceHandler(standard =>
        {
            if (settings.EnableRetry)
            {
                standard.Retry.MaxRetryAttempts = settings.MaxRetryAttempts;
                standard.Retry.Delay = TimeSpan.FromMilliseconds(100);
                standard.Retry.UseJitter = true;
            }
            else
            {
                standard.Retry.MaxRetryAttempts = 1;
                standard.Retry.ShouldHandle = _ => Polly.PredicateResult.False();
            }

            standard.AttemptTimeout.Timeout = settings.AttemptTimeout;
            standard.TotalRequestTimeout.Timeout = settings.TotalRequestTimeout;

            standard.CircuitBreaker.FailureRatio = settings.CircuitBreakerFailureRatio;
            standard.CircuitBreaker.MinimumThroughput = settings.CircuitBreakerMinimumThroughput;
            standard.CircuitBreaker.SamplingDuration = settings.CircuitBreakerSamplingDuration;

            standard.RateLimiter.DefaultRateLimiterOptions.PermitLimit = settings.ConcurrencyLimit;
            standard.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
            standard.RateLimiter.DefaultRateLimiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        });

        builder.AddHttpMessageHandler<CorrelationPropagationHandler>();
        return builder;
    }
}
