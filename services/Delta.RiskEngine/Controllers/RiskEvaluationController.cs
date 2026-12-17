using Delta.Common.Domain;
using Delta.RiskEngine.Services;
using Microsoft.AspNetCore.Mvc;

namespace Delta.RiskEngine.Controllers;

[ApiController]
[Route("api/v1/risk")]
public sealed class RiskEvaluationController : ControllerBase
{
    private readonly ParallelRiskEvaluationService _evaluationService;

    public RiskEvaluationController(ParallelRiskEvaluationService evaluationService)
    {
        _evaluationService = evaluationService;
    }

    [HttpPost("evaluate")]
    [ProducesResponseType(typeof(RiskDecision), StatusCodes.Status200OK)]
    public async Task<RiskDecision> Evaluate([FromBody] RiskEvaluationRequest request, CancellationToken cancellationToken)
    {
        return await _evaluationService.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
