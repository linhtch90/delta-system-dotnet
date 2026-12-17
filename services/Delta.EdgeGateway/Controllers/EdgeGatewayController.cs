using Delta.Common.Domain;
using Delta.EdgeGateway.Clients;
using Delta.EdgeGateway.RateLimiting;
using Microsoft.AspNetCore.Mvc;

namespace Delta.EdgeGateway.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class EdgeGatewayController : ControllerBase
{
    private readonly TenantTokenBucketRateLimiter _rateLimiter;
    private readonly IIngestionGatewayClient _ingestionClient;
    private readonly IQueryGatewayClient _queryClient;
    private readonly IBatchGatewayClient _batchClient;

    public EdgeGatewayController(
        TenantTokenBucketRateLimiter rateLimiter,
        IIngestionGatewayClient ingestionClient,
        IQueryGatewayClient queryClient,
        IBatchGatewayClient batchClient)
    {
        _rateLimiter = rateLimiter;
        _ingestionClient = ingestionClient;
        _queryClient = queryClient;
        _batchClient = batchClient;
    }

    [HttpPost("transactions")]
    public async Task<ActionResult<TransactionReceipt>> RouteTransaction([FromBody] TransactionCommand command, CancellationToken cancellationToken)
    {
        var tenantId = RequestContextHolder.Current.TenantId;
        var remaining = await _rateLimiter.CheckAndConsumeTokenAsync(tenantId, cancellationToken).ConfigureAwait(false);
        Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var receipt = await _ingestionClient.SubmitTransactionAsync(command, cancellationToken).ConfigureAwait(false);
        return StatusCode(receipt.IdempotentReplay ? StatusCodes.Status200OK : StatusCodes.Status202Accepted, receipt);
    }

    [HttpGet("analytics/tenants/{tenantId}/summary")]
    public async Task<ActionResult<AnalyticsSummaryDto>> RouteAnalyticsSummary([FromRoute] string tenantId, CancellationToken cancellationToken)
    {
        var remaining = await _rateLimiter.CheckAndConsumeTokenAsync(tenantId, cancellationToken).ConfigureAwait(false);
        Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var summary = await _queryClient.GetTenantSummaryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return Ok(summary);
    }

    [HttpPost("batch/jobs/launch")]
    public async Task<ActionResult<BatchJobExecutionDto>> RouteBatchLaunch([FromBody] BatchJobLaunchRequest request, CancellationToken cancellationToken)
    {
        var tenantId = RequestContextHolder.Current.TenantId;
        var remaining = await _rateLimiter.CheckAndConsumeTokenAsync(tenantId, cancellationToken).ConfigureAwait(false);
        Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var execution = await _batchClient.LaunchBatchJobAsync(request, cancellationToken).ConfigureAwait(false);
        return StatusCode(string.Equals(execution.Status, "COMPLETED", StringComparison.Ordinal) ? StatusCodes.Status200OK : StatusCodes.Status202Accepted, execution);
    }

    [HttpGet("batch/executions/{executionId:long}")]
    public async Task<ActionResult<BatchJobExecutionDto>> RouteBatchExecution([FromRoute] long executionId, CancellationToken cancellationToken)
    {
        var tenantId = RequestContextHolder.Current.TenantId;
        var remaining = await _rateLimiter.CheckAndConsumeTokenAsync(tenantId, cancellationToken).ConfigureAwait(false);
        Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var execution = await _batchClient.GetBatchExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
        return Ok(execution);
    }
}
