---
title: "Calling Downstream Services Safely: Typed HttpClients, Deadlines & Correlation"
series: "series-0-building-production-dotnet10-service"
part: 3
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["client-composition"]
prerequisites: ["series-0/part-02"]
code_refs: ["services/Delta.IngestionService/Clients/FastPathClients.cs", "services/Delta.EdgeGateway/Clients/GatewayClients.cs", "libs/Delta.Observability/DeltaResilienceExtensions.cs", "libs/Delta.Observability/CorrelationPropagationHandler.cs", "libs/Delta.Observability/DownstreamHttpResponseExtensions.cs"]
tests: ["tests/Delta.IngestionService.Tests/IngestionServiceTests.cs", "tests/Delta.EdgeGateway.Tests/EdgeGatewayTests.cs"]
evidence_commands: ["dotnet test tests/Delta.EdgeGateway.Tests/Delta.EdgeGateway.Tests.csproj -c Release"]
devto_tags: ["dotnet", "httpclient", "microservices", "resilience"]
---

# Calling Downstream Services Safely: Typed HttpClients, Deadlines & Correlation

> A call to another service is a distributed-systems boundary, even when it looks like a
> method call. This article shows how Delta System structures typed HTTP clients, propagates
> context, disables retries on money mutations, and preserves downstream error contracts.

## TL;DR

- Define a small interface for each downstream dependency; keep controllers and use cases
  behind that interface.
- Use typed `HttpClient` instances from `IHttpClientFactory` with explicit base addresses.
- Register `Microsoft.Extensions.Http.Resilience` pipelines once through `AddDeltaResilience`.
- Disable retries for money-mutating POST calls; keep timeouts, circuit breakers, and
  concurrency limits.
- Propagate `X-Correlation-Id`, `X-Tenant-Id`, and `Idempotency-Key` with a shared
  `DelegatingHandler`.
- Parse downstream problem details into `DownstreamProblemException` so gateways preserve
  meaningful statuses.

## The problem

Calling `new HttpClient()` per request, or passing correlation headers manually at each call
site, creates several classes of production bugs:

- socket exhaustion or DNS changes ignored by long-lived clients,
- missing timeouts causing threads/tasks to wait indefinitely,
- retries duplicating non-idempotent mutations,
- lost correlation IDs and tenant headers,
- `500` errors hiding a downstream `422` or `409`.

Delta treats downstream calls as a platform concern.

## Interface plus HTTP implementation

Each dependency gets an interface consumed by use cases:

```csharp
public interface IRiskEngineClient
{
    Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default);
}
```

The HTTP composition is separated:

```csharp
public sealed class HttpRiskEngineClient
{
    private readonly HttpClient _httpClient;

    public async Task<RiskDecision> EvaluateAsync(
        RiskEvaluationRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "/api/v1/risk/evaluate", request, DeltaJson.Options, cancellationToken);
        await response.EnsureDeltaSuccessAsync(cancellationToken);
        return await response.Content.ReadFromJsonAsync<RiskDecision>(DeltaJson.Options, cancellationToken)
            ?? throw new InvalidOperationException("Risk engine returned an empty decision.");
    }
}

public sealed class RiskEngineClient : IRiskEngineClient
{
    private readonly HttpRiskEngineClient _inner;
    public RiskEngineClient(HttpRiskEngineClient inner) => _inner = inner;
    public Task<RiskDecision> EvaluateAsync(RiskEvaluationRequest request, CancellationToken cancellationToken = default) =>
        _inner.EvaluateAsync(request, cancellationToken);
}
```

Why the wrapper? `AddHttpClient<TClient>` manages a typed client with handler rotation.
The thin wrapper exposes that typed client through the interface consumers depend on, so
tests can substitute the interface without standing up HTTP.

The gateway uses the same shape for ingestion, query, and batch clients in
[`GatewayClients.cs`](../../../services/Delta.EdgeGateway/Clients/GatewayClients.cs).

## Registration and resilience

Registration happens once per service:

```csharp
builder.Services.AddHttpClient<HttpRiskEngineClient>(client =>
        client.BaseAddress = new Uri(riskUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });
```

And for an idempotent read client:

```csharp
builder.Services.AddHttpClient<HttpQueryGatewayClient>(client =>
        client.BaseAddress = new Uri(queryUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = true });
```

`AddDeltaResilience` configures the standard resilience pipeline and adds the correlation
propagation handler:

- attempt timeout,
- total request timeout,
- circuit breaker,
- concurrency limiter,
- retries only when enabled.

Retries are disabled for mutations via a `ShouldHandle` predicate that always returns
`False`. This matters because Polly requires a positive retry attempt count; disabling retry
through the predicate avoids the awkward “zero attempts” configuration while guaranteeing
the client never replays a charge.

Deadlines compose with the caller’s token. Controllers pass `HttpContext.RequestAborted`’s
token into use cases, and every client passes it to `HttpClient`. A client disconnect
cancels work instead of letting it continue in the background.

## Context propagation without per-call code

[`CorrelationPropagationHandler`](../../../libs/Delta.Observability/CorrelationPropagationHandler.cs)
adds missing headers before the request leaves:

- `X-Correlation-Id` from `RequestContextHolder.Current`,
- `X-Tenant-Id`,
- `Idempotency-Key` when non-empty.

It sets headers only when absent. A caller that explicitly supplies a header keeps control,
which is important for tests and retries with caller-chosen keys.

Because the handler is attached in `AddDeltaResilience`, every typed client registered that
way inherits the behavior. There is no route through which a developer can accidentally call
a downstream service without correlation.

## Preserving downstream error contracts

Suppose ingestion returns `409 DUPLICATE_IN_FLIGHT_REQUEST` or `422 RISK_REJECTED_...`. If
the gateway used only `EnsureSuccessStatusCode()`, it would turn that into an opaque
`HttpRequestException` and likely a `500`.

Instead, [`EnsureDeltaSuccessAsync`](../../../libs/Delta.Observability/DownstreamHttpResponseExtensions.cs)
reads a JSON problem body when present and throws `DownstreamProblemException` with the
original status, title, detail, and error code. The global exception handler renders that as
a proper problem response in the gateway.

```csharp
var statusCode = problem?.Status ?? (int)response.StatusCode;
var title = problem?.Title ?? "DOWNSTREAM_ERROR";
var detail = problem?.Detail ?? $"Downstream service returned HTTP {(int)response.StatusCode}.";
throw new DownstreamProblemException(statusCode, title, detail, errorCode);
```

This keeps error semantics stable across hops: a client calling the gateway sees the same
`409`/`422`/`429` class of outcome that the domain produced, with correlation metadata
added by the gateway’s own exception handler.

## Timeouts, retries, and idempotency in one table

| Operation | Idempotent? | Retry policy | Why |
| :--- | :---: | :--- | :--- |
| Risk evaluation POST | No (consumes velocity) | Disabled | Re-evaluating changes risk counters |
| Ledger commit POST | No (moves money) | Disabled | Duplicate would risk double-charging; ledger unique ID is a backstop |
| Batch launch POST | No (schedules work) | Disabled | Retry could create duplicate executions |
| Analytics summary GET | Yes | Enabled | Safe to retry on transient failure |
| Batch execution GET | Yes | Enabled | Read-only |

## Failure modes

| Failure | Behavior |
| :--- | :--- |
| Downstream slow | Attempt timeout, then `TimeoutRejectedException` → `504` |
| Downstream consistently failing | Circuit opens → `503 CIRCUIT_BREAKER_OPEN` |
| Too much concurrency | Concurrency limiter rejects → `429` |
| Downstream returns `422` | Forwarded as `422` with original title/detail |
| Client disconnects | `Enterprise` `OperationCanceledException`; request stops |
| Missing correlation header | Generated once at ingress and propagated |

## Prove it

```bash
dotnet test tests/Delta.EdgeGateway.Tests/Delta.EdgeGateway.Tests.csproj -c Release
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

`EdgeGatewayTests` includes a case proving that a downstream problem from ingestion is
forwarded with its original `409` status. Ingestion tests verify replay, conflict, and
rejection outcomes with substituted client interfaces.

## Design-defense questions

1. Why define an interface if only one HTTP implementation exists in production?
2. What would go wrong if risk evaluation and ledger commits both enabled retries?
3. How does `HttpClientFactory` solve socket and DNS issues compared with a static
   `HttpClient`?
4. Why does the propagation handler avoid overwriting headers?
5. Why does the gateway preserve downstream `4xx` status codes instead of wrapping them in
   `502`?
6. Where should a per-service timeout budget be decided—client, gateway, or caller?

## Next reading

- [Series 2, Part 2 — Resilience in .NET with Polly v8](../series-2-production-dotnet10-deep-dives/part-02-resilience-with-polly-v8.md)
- [Series 0, Part 4 — Persistence Without Surprises](part-04-persistence-and-outbox.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
