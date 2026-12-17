# 04 — Extending & Maintaining Guide

This guide explains how to make common changes safely while preserving Delta System's
invariants and conventions.

---

## 1. Golden Rules

1. **Controllers own HTTP only.** Business logic belongs in services/use cases; controllers
   validate input and translate results to status codes.
2. **Classic controllers only.** Add `[ApiController]` classes under `Controllers/`. Do not
   add `MapGet`/`MapPost` business handlers; only health endpoints are mapped in `Program.cs`.
3. **Contracts live in `Delta.Common.Domain`.** Change shared DTOs there, update
   `DeltaJsonContext`, and add serialization tests.
4. **No cross-service assembly references.** Services talk over HTTP or Kafka; shared code
   goes in `libs/`.
5. **Constructor injection only.** No service locator or mutable service fields.
6. **Preserve invariants.** Re-read
   [02 — Business Domain & Scenarios](02-business-domain-and-scenarios.md) before touching
   idempotency, risk ordering, ledger transactions, or outbox writes.
7. **Warnings are errors.** Release builds use analyzers and treat warnings as errors.

---

## 2. Adding a New Endpoint to an Existing Service

1. Add request/response records to `libs/Delta.Common.Domain` (usually a file named after
   the domain area) with validation attributes on positional record parameters—not
   `[property:]`—so .NET 10 model validation works.
2. Register the record in `DeltaJsonContext` in `DeltaJson.cs`.
3. Implement the behavior in a service class under `Services/` or `UseCases/`.
4. Add a controller action:

```csharp
[ApiController]
[Route("api/v1/things")]
public sealed class ThingsController : ControllerBase
{
    private readonly ThingService _service;

    public ThingsController(ThingService service) => _service = service;

    [HttpPost]
    [ProducesResponseType(typeof(ThingDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<ThingDto>> Create([FromBody] ThingCommand command, CancellationToken cancellationToken)
    {
        var created = await _service.CreateAsync(command, cancellationToken).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status201Created, created);
    }
}
```

5. Use `DeltaBusinessException` for expected rejections and let the global handler return
   the right status code.
6. Add controller/integration tests under the matching `tests/Delta.*.Tests` project.

---

## 3. Adding a Downstream Client

1. Define an interface in the service's `Clients/` folder.
2. Add an `Http*Client` class that takes `HttpClient` and uses `DeltaJson.Options` plus
   `EnsureDeltaSuccessAsync(cancellationToken)` from `Delta.Observability`.
3. Register a type-safe wrapper and configure resilience:

```csharp
builder.Services.AddHttpClient<HttpFooClient>(client => client.BaseAddress = new Uri(fooUrl))
    .AddDeltaResilience(new DeltaHttpResilienceOptions { EnableRetry = false });
builder.Services.AddSingleton<IFooClient, FooClient>();
```

Use `EnableRetry = true` only for idempotent reads. Money-mutating POSTs must not retry.

---

## 4. Adding a Record to a Cache or Idempotency Flow

- Use `IDistributedKV` for shared primitives and `ITwoTierNearCache` for read models.
- Prefix keys with constants in `CacheKeyPrefixes` (`delta:...`).
- When a read model changes, invalidate the cache key after writes or from stream/settlement
  jobs.
- Idempotency is **lookup → acquire → execute → complete**; always release the lock on
  failure.

---

## 5. Changing the Schema

| Context | Approach |
| :--- | :--- |
| Local and tests | `EnsureCreatedAsync` builds the model on startup (SQLite or PostgreSQL) |
| Production | Apply EF Core migrations/maintenance SQL as part of release |

When adding a table or column:

1. Update the entity and `OnModelCreating` configuration.
2. If it belongs to the shared outbox, update `OutboxModelBuilderExtensions` only.
3. Add a migration or maintenance script and verify with an integration test.
4. Keep column names snake_case and precision explicit (`decimal(19,4)`).

---

## 6. Adding a Batch Job

1. Add a typed input record and an `IJob<TInput>` class under `Services/`.
2. Register the job in `Program.cs` (`AddTransient`).
3. For scheduled jobs, add a recurring wrapper job and a UTC cron trigger in `AddQuartz`
   (cluster-safe under the persistent store).
4. For on-demand jobs, add the name to `BatchJobNames`, extend
   `BatchJobOrchestrationService.LaunchJobAsync` and `ScheduleExecutionAsync`, and update
   the unknown-job error text.
5. Use `IDbContextFactory<BatchDbContext>` inside jobs; never share a context across threads.
6. Write progress checkpoints and persist execution status through the orchestration service.
7. Add integration tests with SQLite and Quartz in-memory.

See [07 — Batch Processing](07-high-performance-batch-processing.md) for engine details.

---

## 7. Adding a Pipeline Stage / Sink to Stream Processing

- Create an interface for the sink and inject it optionally.
- Implement a real adapter plus fallback behavior in `PolyglotAnalyticsSink`.
- Add the sink call to the `Task.WhenAll` fan-out with the shared deadline.
- Add tests that cover success, failure degradation, and batching.

---

## 8. Handling Configuration and Secrets

- Read environment variables first (`RISK_SERVICE_URL`, `ConnectionStrings__Batch`, etc.).
- Use .NET double-underscore env vars for nested options (`Delta__Batch__RecurringEnabled`).
- Never hardcode credentials; compose and Kubernetes manifests in this repository are
  development/production templates.
- When adding a feature flag, default it to the safe/offline-compatible value.

---

## 9. Testing Checklist for Any Change

1. Unit test the business logic.
2. Add an integration test with `WebApplicationFactory<Program>` and mocked downstream
   interfaces where the change is API-visible.
3. Confirm `Delta.Architecture.Tests` still passes (controller style, constructor
   injection, no cross-service references).
4. Run the full solution tests and formatting check:

```bash
dotnet format Delta.slnx --verify-no-changes
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

5. For performance-sensitive changes, run `Delta.LoadAndChaos.Tests` and note percentile
   changes.

---

## 10. Code Conventions

- File-scoped namespaces, nullable enabled, `var` only when the type is apparent.
- Sealed classes for services and records unless inheritance is intentionally designed.
- `TimeProvider` for time; `CancellationToken` everywhere.
- Log with structured parameters and guard expensive log arguments with `IsEnabled`.
- Use `ConfigureAwait(false)` in library/service code; controller actions can follow the
  same pattern.
- Prefer pattern matching `switch` over type checks and casts.
- Keep comments rare; explain invariants with tests and docs.

Continue with [05 — System Design & ADRs](05-system-design-architecture-and-adrs.md).
