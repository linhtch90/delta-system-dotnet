---
title: "Your First Production-Grade .NET 10 API: Classic Controllers, Records & Problem Details"
series: "series-0-building-production-dotnet10-service"
part: 2
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["controllers-validation-problem-details"]
prerequisites: ["series-0/part-01"]
code_refs: ["libs/Delta.Common.Domain/TransactionContracts.cs", "libs/Delta.Common.Domain/RiskContracts.cs", "libs/Delta.Common.Domain/DeltaJson.cs", "libs/Delta.Observability/DeltaObservabilityExtensions.cs", "libs/Delta.Observability/DeltaProblemDetailsExceptionHandler.cs", "services/Delta.RiskEngine/Controllers/RiskEvaluationController.cs"]
tests: ["tests/Delta.RiskEngine.Tests/RiskEngineTests.cs", "tests/Delta.IngestionService.Tests/IngestionServiceTests.cs"]
evidence_commands: ["dotnet test tests/Delta.RiskEngine.Tests/Delta.RiskEngine.Tests.csproj -c Release"]
devto_tags: ["dotnet", "aspnetcore", "api", "validation"]
---

# Your First Production-Grade .NET 10 API: Classic Controllers, Records & Problem Details

> An API is more than routes. It is a contract about validation, serialization, error
> shapes, and HTTP status codes. This article shows the controller-only style used across
> Delta System and the shared infrastructure that makes every service behave consistently.

## TL;DR

- Business endpoints live in `[ApiController]` classes deriving from `ControllerBase`; no
  minimal API handlers.
- Request contracts are immutable records with data annotations on constructor parameters.
- JSON contracts are camelCase, source-generation friendly, and serialize the `RiskDecision`
  hierarchy with an explicit `status` discriminator.
- Validation failures and exceptions return RFC 9457 `application/problem+json` with
  `errorCode`, `correlationId`, `tenantId`, and `timestamp`.
- Shared MVC configuration lives in `Delta.Observability`, not copied per service.

## The problem

If each service invents its own API conventions, clients pay the price:

- One endpoint returns `{ "error": "..." }`, another returns a naked string.
- Validation failures use `400` in one service and `422` in another for the same cause.
- Missing fields produce stack traces or `500` responses.
- Enum and bool JSON formatting differs between services.
- Error bodies omit the correlation ID operators need for tracing.

Delta centralizes these decisions through shared defaults and a small set of controller
patterns.

## Controller shape

Here is the risk evaluation endpoint:

```csharp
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
    public async Task<RiskDecision> Evaluate(
        [FromBody] RiskEvaluationRequest request,
        CancellationToken cancellationToken)
    {
        return await _evaluationService.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
```

The controller does three things and stops: bind input, call a service with the request
cancellation token, return a typed result. Status mapping that depends on business outcomes
stays explicit in controllers such as ingestion, where a replay returns `200` and new
accepted work returns `202`.

## Immutable request contracts with validation

Request DTOs use records with init-only properties and data annotations:

```csharp
public sealed record RiskEvaluationRequest
{
    [Required(ErrorMessage = "correlationId is required")]
    public string? CorrelationId { get; init; }

    [Range(typeof(decimal), "0.01", "79228162514264337593543950335",
        ErrorMessage = "amount must be strictly positive")]
    public decimal Amount { get; init; }

    // ...
}
```

Two details learned from .NET 10 behavior:

- For positional records, place validation attributes on the constructor parameter itself,
  not `[property: ...]`. MVC model validation in this setup associates metadata with the
  parameter; the `property:` target produces a validation-metadata mismatch at request time.
- Business rule limits beyond basic shape validation belong in services. The contract stops
  nulls, empty strings, and non-positive amounts; it does not encode fraud policy.

For batch requests with defaults, `BatchJobLaunchRequest` normalizes values in property
initializers (for example, `partitionCount <= 0` becomes `8`) before validation runs.

## JSON contracts and the polymorphic decision

`DeltaJson.Options` configures camelCase naming, case-insensitive reads, null omission, and
a resolver chain with source-generated metadata plus a reflection fallback. MVC applies the
same resolver through `DeltaObservabilityExtensions`.

`RiskDecision` is a sealed hierarchy: `Approved`, `Rejected`, or `ManualReviewRequired`.
Clients need to know which one they received, so JSON carries a `status` discriminator.

A `JsonConverterFactory` handles both base-typed and runtime-typed serialization:

```json
{
  "status": "REJECTED",
  "riskScore": 0.95,
  "reasonCode": "HIGH_RISK_THRESHOLD_EXCEEDED",
  "description": "Transaction blocked by real-time risk policy",
  "evaluationMicros": 120
}
```

Why a converter instead of relying only on attributes? ASP.NET Core may serialize using the
runtime derived type rather than the declared base type. Attaching the converter factory to
both the base and derived types guarantees the discriminator is present either way.

## One error format for validation and exceptions

When model validation fails, `[ApiController]` normally returns an automatic `400`.
Delta replaces that factory in `DeltaObservabilityExtensions` so the response matches the
platform contract:

```json
{
  "type": "https://delta.io/errors/validation-failed",
  "title": "VALIDATION_FAILED",
  "status": 400,
  "detail": "Amount: amount must be strictly positive; AccountId: accountId is required",
  "errorCode": "VALIDATION_FAILED",
  "correlationId": "corr-7f3c",
  "tenantId": "tenant-acme",
  "timestamp": "2026-12-18T10:00:00Z",
  "errors": { "Amount": ["amount must be strictly positive"] }
}
```

Thrown exceptions go through
[`DeltaProblemDetailsExceptionHandler`](../../../libs/Delta.Observability/DeltaProblemDetailsExceptionHandler.cs),
an `IExceptionHandler` that maps:

| Exception | Status | Error code |
| :--- | :---: | :--- |
| `DeltaBusinessException` | As declared | Declared error code |
| `DownstreamProblemException` | Downstream status | Downstream code/title |
| Circuit breaker open | `503` | `CIRCUIT_BREAKER_OPEN` |
| Concurrency/rate limiter rejection | `429` | `RATE_LIMIT_OR_BULKHEAD_EXCEEDED` |
| Timeout rejection | `504` | `UPSTREAM_TIMEOUT` |
| Unexpected error | `500` | `INTERNAL_ERROR` |

The middleware ordering matters: correlation middleware runs before the exception handler so
problem responses can include correlation and tenant information.

## Registration is shared, not repeated

Each service starts with:

```csharp
builder.AddDeltaObservability("delta-risk-engine");
```

That extension registers problem details, exception handling, MVC JSON options, validation
error formatting, health checks, OpenTelemetry, and controllers. A service then adds its own
controllers without recreating API conventions.

## Failure modes to avoid

| Mistake | Result | Fix |
| :--- | :--- | :--- |
| Throwing raw exceptions for business denials | `500` or inconsistent bodies | Throw `DeltaBusinessException` |
| Hand-writing error JSON per controller | Drifting contracts | Shared exception handler and factory |
| Returning entity types directly | Schema leaks and over-posting | Explicit request/response records |
| Putting `[property:]` validation on positional records | Validation metadata issues | Plain parameter attributes |
| Forgetting `CancellationToken` | Work continues after client disconnect | Accept and pass it everywhere |
| Using runtime-derived JSON without discriminator handling | Ambiguous decision payloads | Converter factory with `status` |

## Prove it

```bash
dotnet test tests/Delta.RiskEngine.Tests/Delta.RiskEngine.Tests.csproj -c Release
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

The tests exercise valid requests, validation failures with `VALIDATION_FAILED`, domain
rejections with `422` problems, idempotent replay `200`, and in-flight duplicates `409`.

## Design-defense questions

1. Why keep controllers thin and place outcome-to-status mapping where the outcome is known?
2. What is the trade-off of customizing `InvalidModelStateResponseFactory` globally?
3. Why does `RiskDecision` need a discriminator if each subtype has unique fields?
4. How would source-generated JSON behave if a new shared record is not registered in the
   context?
5. Why include `correlationId` in a `400` validation response?

## Next reading

- [Series 0, Part 1 — Tracing One $50 Payment End to End](part-01-from-monolith-to-services.md)
- [Series 2, Part 1 — AsyncLocal, DelegatingHandlers & Correlation](../series-2-production-dotnet10-deep-dives/part-01-asynclocal-correlation-request-context.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
