using System.Diagnostics;
using Delta.Common.Domain;

namespace Delta.Observability;

public sealed class CorrelationPropagationHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var context = RequestContextHolder.Current;

        SetHeaderIfMissing(request, RequestContextHolder.HeaderCorrelationId, context.CorrelationId);
        SetHeaderIfMissing(request, RequestContextHolder.HeaderTenantId, context.TenantId);

        if (!string.IsNullOrWhiteSpace(context.IdempotencyKey))
        {
            SetHeaderIfMissing(request, RequestContextHolder.HeaderIdempotencyKey, context.IdempotencyKey);
        }

        Activity.Current?.SetTag("delta.correlation_id", context.CorrelationId);
        Activity.Current?.SetTag("delta.tenant_id", context.TenantId);

        return base.SendAsync(request, cancellationToken);
    }

    private static void SetHeaderIfMissing(HttpRequestMessage request, string name, string value)
    {
        if (!request.Headers.Contains(name))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }
}
