---
title: "AsyncLocal, DelegatingHandlers & Correlation: Request Context Done Right"
series: "series-2-production-dotnet10-deep-dives"
part: 1
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["request-context", "correlation"]
prerequisites: ["series-0/part-01"]
code_refs: ["libs/Delta.Common.Domain/RequestContext.cs", "libs/Delta.Common.Domain/RequestContextHolder.cs", "libs/Delta.Observability/CorrelationMiddleware.cs", "libs/Delta.Observability/CorrelationPropagationHandler.cs"]
tests: ["tests/Delta.Observability.Tests/ObservabilityTests.cs", "tests/Delta.Common.Domain.Tests/RequestContextTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release"]
devto_tags: ["dotnet", "aspnetcore", "architecture", "observability"]
---

# AsyncLocal, DelegatingHandlers & Correlation: Request Context Done Right

> In a distributed system, a missing correlation ID turns every incident into archaeology.
> This article shows how Delta System carries request identity through async code, logs,
> spans, and outbound HTTP calls using an immutable context and a small number of disciplined
> primitives.

## TL;DR

- Use an **immutable** request context, not a bag of mutable properties.
- Store it in `AsyncLocal<T>` through a disposable scope that restores the previous value.
- Extract and echo headers in middleware; add missing headers in a `DelegatingHandler`.
- Enrich logs and spans from the same context; never pass correlation IDs as method
  parameters through every layer.
- Treat ambient context as a convenience for request-scoped work, not as global state for
  background jobs.

## The problem

Consider a single payment request:

- The gateway receives `X-Correlation-Id`, `X-Tenant-Id`, and `Idempotency-Key`.
- Ingestion calls risk and ledger with `HttpClient`.
- The ledger writes rows and stages an outbox event.
- The response returns problem details on failure.
- Operators later search logs and traces by correlation ID.

Without a consistent context mechanism, teams resort to one of these:

1. Passing six strings through every method signature.
2. Reading headers inside every service class.
3. Using static fields or thread-local storage that breaks across `await`.
4. Forgetting to forward headers on one client and losing the trace at the worst hop.

Delta System uses three small pieces to avoid all four:

1. An immutable [`RequestContext`](../../../libs/Delta.Common.Domain/RequestContext.cs).
2. An `AsyncLocal` scope in
   [`RequestContextHolder`](../../../libs/Delta.Common.Domain/RequestContextHolder.cs).
3. Middleware and a delegating handler in `Delta.Observability` to create and propagate it.

![Delta System fast path and streaming sequence](../../architecture/data-flow-sequence.svg)

*Correlation travels with the request through every synchronous hop and into emitted events.*

## The immutable context

The context is a record with four values:

```csharp
public sealed record RequestContext
{
    public string CorrelationId { get; }
    public string TenantId { get; }
    public string IdempotencyKey { get; }
    public DateTimeOffset ReceivedAt { get; }
}
```

The constructor normalizes blanks:

- missing correlation ID → new GUID,
- missing tenant → `"default-tenant"`,
- missing idempotency key → the correlation ID,
- missing timestamp → now.

Normalization happens once at the boundary. Every downstream component can assume the
fields are non-empty, which removes defensive checks from the middle of the call path.
Immutability also means no caller can silently change the tenant or correlation ID after
validation.

## AsyncLocal scope mechanics

`RequestContextHolder` wraps an `AsyncLocal<RequestContext?>`:

```csharp
public static IDisposable BeginScope(RequestContext context)
{
    var previous = CurrentContext.Value;
    CurrentContext.Value = context;
    return new Scope(previous);
}
```

The returned scope restores `previous` on dispose. This gives a deterministic stack:

```csharp
using var scope = RequestContextHolder.BeginScope(requestContext);
await _next(context);
```

Why `AsyncLocal<T>` works here: it flows with the execution context across `await`,
`Task.WhenAll`, and tasks started inside the scope. Two important consequences follow:

- A request handler can call nested async methods without threading parameters manually.
- A fire-and-forget task started inside the request captures the context. That is often
  useful for in-request fan-out, but dangerous for work that outlives the request because the
  context (including a tenant identity) may be captured longer than intended.

`CallWithAsync` provides the same scope for tests and background dispatchers:

```csharp
await RequestContextHolder.CallWithAsync(context, () => useCase.ProcessAsync(command));
```

The context is restored even when the delegate throws.

## Creating context at the HTTP boundary

The middleware is the only place that reads inbound headers:

```csharp
var correlationId = context.Request.Headers[RequestContextHolder.HeaderCorrelationId].ToString();
var tenantId = context.Request.Headers[RequestContextHolder.HeaderTenantId].ToString();
var idempotencyKey = context.Request.Headers[RequestContextHolder.HeaderIdempotencyKey].ToString();

var requestContext = new RequestContext(correlationId, tenantId, idempotencyKey);
```

[`CorrelationMiddleware`](../../../libs/Delta.Observability/CorrelationMiddleware.cs) then:

1. Echoes correlation and tenant headers on the response even when the caller omitted them.
2. Opens the request scope.
3. Adds `correlationId` and `tenantId` to the logging scope.
4. Tags the current `Activity` with `delta.correlation_id` and `delta.tenant_id`.

Echoing generated values is useful for clients and operators: a browser or test harness can
read the assigned correlation ID from the response and include it in a bug report.

Ordering in the ASP.NET Core pipeline matters. The middleware is installed before exception
handling so problem responses generated for thrown exceptions still execute inside the
scope and can include `correlationId` and `tenantId` in their extensions.

## Propagating to downstream calls

Outbound HTTP calls need the same information. Rather than every client remembering to set
headers,
[`CorrelationPropagationHandler`](../../../libs/Delta.Observability/CorrelationPropagationHandler.cs)
is registered in the `HttpClient` pipeline:

```csharp
protected override Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request,
    CancellationToken cancellationToken)
{
    var context = RequestContextHolder.Current;
    SetHeaderIfMissing(request, RequestContextHolder.HeaderCorrelationId, context.CorrelationId);
    SetHeaderIfMissing(request, RequestContextHolder.HeaderTenantId, context.TenantId);
    if (!string.IsNullOrWhiteSpace(context.IdempotencyKey))
    {
        SetHeaderIfMissing(request, RequestContextHolder.HeaderIdempotencyKey, context.IdempotencyKey);
    }
    return base.SendAsync(request, cancellationToken);
}
```

Two details are deliberate:

- **Set-if-missing**, not overwrite. A caller that explicitly supplies a header (for example
  a retry test or a synthetic request) keeps control.
- **One handler for all typed clients.** `AddDeltaResilience` adds this handler, so ingestion
  clients, gateway clients, and future clients inherit the behavior automatically. There is
  no per-client header boilerplate to forget.

## Bringing context into logs and traces

The middleware opens a logging scope:

```csharp
var logState = new Dictionary<string, object?>
{
    ["correlationId"] = requestContext.CorrelationId,
    ["tenantId"] = requestContext.TenantId
};
using var logScope = _logger.BeginScope(logState);
```

Structured logs written later in the request inherit those values when the logging provider
includes scopes. At the same time, the current `Activity` is tagged so traces and metrics
carry the same keys. Problem responses from `DeltaProblemDetailsExceptionHandler` pull
`RequestContextHolder.Current` to populate `correlationId` and `tenantId` extensions.

This creates one consistent identifier across four surfaces:

| Surface | Where it appears |
| :--- | :--- |
| HTTP | Request/response `X-Correlation-Id` |
| Logs | Logging scope fields |
| Traces | Activity tags |
| Errors | Problem details extensions |

## What AsyncLocal is not for

`AsyncLocal<T>` is request-scoped convenience, not a global variable.

- **Do not mutate it.** Replace via a nested scope if a sub-operation needs different
  values; never change fields on a shared context object.
- **Do not rely on it in hosted services.** A `BackgroundService` starts outside any request.
  Create an explicit `RequestContext` for scheduled work and wrap execution in
  `CallWithAsync`.
- **Do not assume it survives message transport.** Kafka consumers receive headers and
  must build their own context; the outbox carries correlation and tenant fields on the
  event for this reason.
- **Dispose scopes in reverse order.** Nested scopes restore the previous value; using `using`
  around the awaited call is the simplest discipline.

## Failure modes

| Mistake | Symptom | Fix |
| :--- | :--- | :--- |
| Forgetting to register handler on a client | Trace breaks at one hop | Add the handler in shared client registration |
| Overwriting inbound headers | Clients cannot correlate their own retries | Set-if-missing |
| Using `ThreadLocal` | Context disappears after `await` | Use `AsyncLocal` |
| Mutable context shared across tasks | Cross-request leakage | Immutable record + scope |
| Background job reads ambient context | Wrong tenant or `default-tenant` | Explicit context in job initialization |
| Missing `using` on scope | Context leaks to subsequent work on the same async flow | Dispose the scope |

## Prove it

Run the observability and context tests:

```bash
dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release
dotnet test tests/Delta.Common.Domain.Tests/Delta.Common.Domain.Tests.csproj -c Release
```

The first suite verifies header extraction, response echoing, scope restoration, set-if-missing
propagation, and problem-detail extensions. The second verifies normalization and scope
behavior across `Task.WhenAll` and failure paths.

Read the relevant tests:
[`ObservabilityTests.cs`](../../../tests/Delta.Observability.Tests/ObservabilityTests.cs) and
[`RequestContextTests.cs`](../../../tests/Delta.Common.Domain.Tests/RequestContextTests.cs).

## Design-defense questions

1. Why is the context created in middleware rather than in each controller?
2. What happens to the correlation ID when a retry is handled by a downstream resilience
   pipeline? What happens to the idempotency key?
3. Why does `CorrelationPropagationHandler` avoid overwriting existing headers?
4. How would you propagate context to a Quartz job that runs at 02:00 UTC?
5. What is the risk of starting `Task.Run` inside a request that uses ambient context?
6. Why does the problem-details handler include context fields in error responses?

## Next reading

- [Series 1, Part 1 — Service Boundaries That Hold](../series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md)
- [Series 3, Part 1 — Benchmarking Honestly](../series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)
- [Developer guide: observability and performance](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
