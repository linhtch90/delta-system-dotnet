using Delta.Common.Domain;
using Delta.LedgerService.Services;
using Microsoft.AspNetCore.Mvc;

namespace Delta.LedgerService.Controllers;

[ApiController]
[Route("api/v1/ledger")]
public sealed class LedgerController : ControllerBase
{
    private readonly LedgerCommandService _ledgerCommandService;

    public LedgerController(LedgerCommandService ledgerCommandService)
    {
        _ledgerCommandService = ledgerCommandService;
    }

    [HttpPost("entries")]
    [ProducesResponseType(typeof(LedgerEntryDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<LedgerEntryDto>> RecordEntry([FromBody] LedgerEntryDto command, CancellationToken cancellationToken)
    {
        var committed = await _ledgerCommandService.CommitTransactionAsync(command, cancellationToken).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status201Created, committed);
    }
}
