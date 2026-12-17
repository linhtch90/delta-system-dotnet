using System.Diagnostics;
using Delta.Common.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Delta.Observability;

public sealed class CorrelationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationMiddleware> _logger;

    public CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = context.Request.Headers[RequestContextHolder.HeaderCorrelationId].ToString();
        var tenantId = context.Request.Headers[RequestContextHolder.HeaderTenantId].ToString();
        var idempotencyKey = context.Request.Headers[RequestContextHolder.HeaderIdempotencyKey].ToString();

        var requestContext = new RequestContext(correlationId, tenantId, idempotencyKey);

        context.Response.Headers[RequestContextHolder.HeaderCorrelationId] = requestContext.CorrelationId;
        context.Response.Headers[RequestContextHolder.HeaderTenantId] = requestContext.TenantId;

        using var scope = RequestContextHolder.BeginScope(requestContext);

        var logState = new Dictionary<string, object?>
        {
            ["correlationId"] = requestContext.CorrelationId,
            ["tenantId"] = requestContext.TenantId
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            logState["idempotencyKey"] = requestContext.IdempotencyKey;
        }

        using var logScope = _logger.BeginScope(logState);
        Activity.Current?.SetTag("delta.correlation_id", requestContext.CorrelationId);
        Activity.Current?.SetTag("delta.tenant_id", requestContext.TenantId);

        await _next(context).ConfigureAwait(false);
    }
}
