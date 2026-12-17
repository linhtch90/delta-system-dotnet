namespace Delta.Common.Domain;

public sealed record RequestContext
{
    public const string DefaultTenantId = "default-tenant";
    public const string SystemCorrelationId = "system";

    public RequestContext(
        string? correlationId = null,
        string? tenantId = null,
        string? idempotencyKey = null,
        DateTimeOffset? receivedAt = null)
    {
        CorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("D")
            : correlationId.Trim();
        TenantId = string.IsNullOrWhiteSpace(tenantId) ? DefaultTenantId : tenantId.Trim();
        IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? CorrelationId : idempotencyKey.Trim();
        ReceivedAt = receivedAt ?? DateTimeOffset.UtcNow;
    }

    public string CorrelationId { get; }

    public string TenantId { get; }

    public string IdempotencyKey { get; }

    public DateTimeOffset ReceivedAt { get; }

    public static RequestContext SystemDefault() =>
        new(SystemCorrelationId, DefaultTenantId, string.Empty, DateTimeOffset.UtcNow);
}
