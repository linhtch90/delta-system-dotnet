---
name: dotnet-controllers
description: Add or modify classic ASP.NET Core controller endpoints in Delta System following project conventions.
---

# Adding a Controller Endpoint

1. Define request/response records in `libs/Delta.Common.Domain` and register them in
   `DeltaJsonContext`.
2. Implement logic in a service/use case with constructor injection and `CancellationToken`.
3. Create or extend an `[ApiController]` class under `Controllers/`:

```csharp
[ApiController]
[Route("api/v1/resource")]
public sealed class ResourceController : ControllerBase
{
    private readonly ResourceService _service;
    public ResourceController(ResourceService service) => _service = service;

    [HttpPost]
    [ProducesResponseType(typeof(ResourceDto), StatusCodes.Status202Accepted)]
    public async Task<ActionResult<ResourceDto>> Create([FromBody] ResourceCommand command, CancellationToken cancellationToken)
    {
        var result = await _service.CreateAsync(command, cancellationToken).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status202Accepted, result);
    }
}
```

4. Throw `DeltaBusinessException` for expected rejections; the global handler renders RFC
   9457 problems.
5. For downstream calls, create an interface + `Http*Client` using `DeltaJson.Options` and
   `EnsureDeltaSuccessAsync`, register with `AddDeltaResilience` (retry off for mutations).
6. Add a `WebApplicationFactory<Program>` test with in-memory substitutes.
7. Run `dotnet test` for the module and `Delta.Architecture.Tests`.
