using Delta.Common.Domain;
using Delta.QueryService.Services;
using Microsoft.AspNetCore.Mvc;

namespace Delta.QueryService.Controllers;

[ApiController]
[Route("api/v1/analytics")]
public sealed class AnalyticsQueryController : ControllerBase
{
    private readonly AnalyticsQueryService _analyticsQueryService;

    public AnalyticsQueryController(AnalyticsQueryService analyticsQueryService)
    {
        _analyticsQueryService = analyticsQueryService;
    }

    [HttpGet("tenants/{tenantId}/summary")]
    [ProducesResponseType(typeof(AnalyticsSummaryDto), StatusCodes.Status200OK)]
    public async Task<AnalyticsSummaryDto> GetTenantSummary([FromRoute] string tenantId, CancellationToken cancellationToken)
    {
        return await _analyticsQueryService.GetTenantSummaryAsync(tenantId, cancellationToken).ConfigureAwait(false);
    }

    [HttpGet("tenants/{tenantId}/telemetry")]
    [ProducesResponseType(typeof(IReadOnlyList<ValidatedTransactionEvent>), StatusCodes.Status200OK)]
    public async Task<IReadOnlyList<ValidatedTransactionEvent>> GetTenantTelemetry(
        [FromRoute] string tenantId,
        [FromQuery] string? bucketDay,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        return await _analyticsQueryService.GetTenantTelemetryAsync(tenantId, bucketDay, limit, cancellationToken).ConfigureAwait(false);
    }
}
