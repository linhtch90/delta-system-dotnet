using System.Net;
using Delta.Common.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Delta.Observability;

public sealed class DeltaProblemDetailsExceptionHandler : IExceptionHandler
{
    private readonly ILogger<DeltaProblemDetailsExceptionHandler> _logger;
    private readonly TimeProvider _timeProvider;

    public DeltaProblemDetailsExceptionHandler(ILogger<DeltaProblemDetailsExceptionHandler> logger, TimeProvider timeProvider)
    {
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (statusCode, errorCode, detail) = Map(exception);

        if (statusCode >= 500)
        {
            _logger.LogError(exception, "Unhandled request failure mapped to {StatusCode} {ErrorCode}", statusCode, errorCode);
        }
        else
        {
            _logger.LogWarning(exception, "Request rejected with {StatusCode} {ErrorCode}", statusCode, errorCode);
        }

        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/problem+json";

        if (httpContext.Response.HasStarted)
        {
            return true;
        }

        var problem = DeltaProblemFactory.Create(httpContext, statusCode, errorCode, detail, _timeProvider.GetUtcNow());
        await httpContext.Response.WriteAsJsonAsync(problem, DeltaJson.Options, "application/problem+json", cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static (int StatusCode, string ErrorCode, string Detail) Map(Exception exception) =>
        exception switch
        {
            DeltaBusinessException business => ((int)business.StatusCode, business.ErrorCode, business.Message),
            DownstreamProblemException downstream => (downstream.StatusCode, downstream.ErrorCode ?? downstream.Title, downstream.Detail),
            BrokenCircuitException => ((int)HttpStatusCode.ServiceUnavailable, "CIRCUIT_BREAKER_OPEN", "Downstream circuit breaker is open; retry shortly."),
            RateLimiterRejectedException => ((int)HttpStatusCode.TooManyRequests, "RATE_LIMIT_OR_BULKHEAD_EXCEEDED", "Concurrency or rate limit exceeded for downstream dependency."),
            TimeoutRejectedException => ((int)HttpStatusCode.GatewayTimeout, "UPSTREAM_TIMEOUT", "Downstream dependency did not respond within the configured timeout."),
            BadHttpRequestException badRequest => (badRequest.StatusCode, "BAD_REQUEST", badRequest.Message),
            HttpRequestException => ((int)HttpStatusCode.BadGateway, "UPSTREAM_UNAVAILABLE", "Downstream dependency is unavailable."),
            _ => ((int)HttpStatusCode.InternalServerError, "INTERNAL_ERROR", "Unexpected error processing the request.")
        };
}

public static class DeltaProblemFactory
{
    public static ProblemDetails Create(HttpContext httpContext, int statusCode, string errorCode, string detail, DateTimeOffset timestamp)
    {
        var context = RequestContextHolder.Current;
        var typeSlug = errorCode.ToLowerInvariant().Replace('_', '-');
        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = errorCode,
            Detail = detail,
            Type = $"https://delta.io/errors/{typeSlug}",
            Instance = httpContext.Request.Path
        };
        problem.Extensions["errorCode"] = errorCode;
        problem.Extensions["correlationId"] = context.CorrelationId;
        problem.Extensions["tenantId"] = context.TenantId;
        problem.Extensions["timestamp"] = timestamp;
        return problem;
    }
}
