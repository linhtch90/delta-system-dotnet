using Delta.BatchProcessor.Services;
using Delta.Common.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Delta.BatchProcessor.Controllers;

[ApiController]
[Route("api/v1/batch")]
public sealed class BatchJobController : ControllerBase
{
    private readonly BatchJobOrchestrationService _orchestrationService;

    public BatchJobController(BatchJobOrchestrationService orchestrationService)
    {
        _orchestrationService = orchestrationService;
    }

    [HttpPost("jobs/launch")]
    [ProducesResponseType(typeof(BatchJobExecutionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(BatchJobExecutionDto), StatusCodes.Status202Accepted)]
    public async Task<ActionResult<BatchJobExecutionDto>> LaunchJob([FromBody] BatchJobLaunchRequest request, CancellationToken cancellationToken)
    {
        var execution = await _orchestrationService.LaunchJobAsync(request, cancellationToken).ConfigureAwait(false);
        return StatusCode(
            string.Equals(execution.Status, "COMPLETED", StringComparison.Ordinal)
                ? StatusCodes.Status200OK
                : StatusCodes.Status202Accepted,
            execution);
    }

    [HttpGet("executions/{executionId:long}")]
    [ProducesResponseType(typeof(BatchJobExecutionDto), StatusCodes.Status200OK)]
    public async Task<BatchJobExecutionDto> GetExecution([FromRoute] long executionId, CancellationToken cancellationToken)
    {
        return await _orchestrationService.GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
    }

    [HttpGet("settlements/{settlementDate}")]
    [ProducesResponseType(typeof(IReadOnlyList<TenantSettlementSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IReadOnlyList<TenantSettlementSummaryDto>> GetSettlementReports([FromRoute] string settlementDate, CancellationToken cancellationToken)
    {
        return await _orchestrationService.GetSettlementReportsAsync(settlementDate, cancellationToken).ConfigureAwait(false);
    }
}
