using Delta.Common.Domain;
using Delta.IngestionService.UseCases;
using Microsoft.AspNetCore.Mvc;

namespace Delta.IngestionService.Controllers;

[ApiController]
[Route("api/v1/transactions")]
public sealed class IngestionController : ControllerBase
{
    private readonly IngestionOrchestrationUseCase _orchestrationUseCase;

    public IngestionController(IngestionOrchestrationUseCase orchestrationUseCase)
    {
        _orchestrationUseCase = orchestrationUseCase;
    }

    [HttpPost]
    [ProducesResponseType(typeof(TransactionReceipt), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(TransactionReceipt), StatusCodes.Status200OK)]
    public async Task<ActionResult<TransactionReceipt>> Ingest([FromBody] TransactionCommand command, CancellationToken cancellationToken)
    {
        var receipt = await _orchestrationUseCase.ProcessTransactionAsync(command, cancellationToken).ConfigureAwait(false);
        return StatusCode(receipt.IdempotentReplay ? StatusCodes.Status200OK : StatusCodes.Status202Accepted, receipt);
    }
}
