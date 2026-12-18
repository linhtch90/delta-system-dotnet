---
title: "The Zero-Docker Test Pyramid for Distributed .NET Systems"
series: "series-4-engineering-practice-ai-native"
part: 1
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["testing-strategy"]
prerequisites: ["series-0/part-07"]
code_refs: ["tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs", "tests/Delta.Architecture.Tests/ArchitectureTests.cs", "tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "tests/Delta.Observability.Tests/ObservabilityTests.cs"]
tests: ["tests/Delta.Architecture.Tests/ArchitectureTests.cs", "tests/Delta.LedgerService.Tests/LedgerServiceTests.cs"]
evidence_commands: ["dotnet test Delta.slnx -c Release --no-build"]
devto_tags: ["dotnet", "testing", "architecture", "softwareengineering"]
---

# The Zero-Docker Test Pyramid for Distributed .NET Systems

> Fast, deterministic tests are a competitive advantage. Delta System runs 120+ tests across
> twelve modules without requiring Docker, while still exercising real HTTP pipelines,
> database models, Quartz scheduling, and chaos scenarios. This article explains the layers
> and the boundaries of that approach.

## TL;DR

- Layer tests by what they prove: domain logic, service behavior, hosted HTTP integration,
  architecture governance, and chaos/load invariants.
- Run offline tests with SQLite, in-memory cache/idempotency primitives, and substituted
  HTTP client interfaces.
- Use `WebApplicationFactory<Program>` to test controllers, middleware, validation, and error
  handling through a real ASP.NET Core pipeline.
- Encode architecture rules as tests so boundaries fail CI instead of drifting.
- Keep a separate live-stack layer (compose + k6) for broker, database, and wire behavior.
- Offline tests prove logic; they do not prove production infrastructure behavior.

## Why zero-Docker by default

A test suite that needs external services for every run has hidden costs:

- slow feedback and flaky startup ordering,
- developers skipping tests locally,
- CI requiring service orchestration for unit-level changes,
- coupling test failures to environment configuration.

Delta’s default suite runs in seconds. Docker is opt-in for live verification.

## The five offline layers

### Layer 1 — Domain and contract tests

Project: `Delta.Common.Domain.Tests`

What it proves:

- `RequestContext` normalization and immutability,
- `AsyncLocal` scope restoration across `Task.WhenAll` and exceptions,
- JSON serialization with camelCase and the `RiskDecision` discriminator,
- batch request defaults and validation attributes.

These tests are pure and instant. They catch API contract regressions before any service is
started.

### Layer 2 — Component/service tests

Projects: `Delta.Cache.Tests`, `Delta.Observability.Tests`, `Delta.Outbox.Tests`, plus
service test projects.

Techniques:

- in-memory `IDistributedKV` for idempotency/cache semantics,
- substitute interfaces for downstream clients (`IRiskEngineClient`, `ILedgerServiceClient`),
- SQLite connections for EF Core and outbox tests,
- substituted `IRiskEngineClient` with task gates to simulate in-flight requests.

Example: ingestion replay test uses the real idempotency service and real use case, with a
substituted risk client that counts calls. It asserts that a replay returns `200` and risk
was called once.

### Layer 3 — Hosted HTTP integration with `WebApplicationFactory`

Projects: `Delta.RiskEngine.Tests`, `Delta.IngestionService.Tests`,
`Delta.LedgerService.Tests`, `Delta.EdgeGateway.Tests`, `Delta.QueryService.Tests`,
`Delta.BatchProcessor.Tests`.

`WebApplicationFactory<Program>` starts the real service pipeline in-process. Tests exercise:

- routing and controller model binding,
- validation response factory,
- JSON serialization and discriminators,
- correlation middleware and response headers,
- exception handler status/body mapping,
- DI composition.

Factories override registrations via `ConfigureServices` and configuration via
`ConfigureAppConfiguration`:

```csharp
builder.ConfigureAppConfiguration((_, configuration) =>
{
    configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:Batch"] = $"Data Source={_dbPath};Default Timeout=30",
        ["Delta:Batch:RecurringEnabled"] = "false",
        ["Delta:Batch:LaunchSyncWaitMillis"] = "10000"
    });
});
```

The database layer uses SQLite:

- shared in-memory connection for scoped services,
- temporary file for batch/Quartz where factories create new connections,
- `EnsureCreated` builds the EF model.

### Layer 4 — Architecture governance tests

Project: `Delta.Architecture.Tests`

These tests enforce non-functional constraints across assemblies:

- every business controller derives from `ControllerBase` and carries `[ApiController]` and
  attribute routes;
- controllers do not hold `DbContext`/repository fields;
- domain contracts live in `Delta.Common.Domain` with no service references;
- services do not reference other service assemblies;
- shared libraries do not reference services;
- constructor-injection fields are read-only;
- ingestion use case depends on interfaces, not concrete HTTP clients.

When an architectural rule matters, make it a test. Code review memory is not a governance
mechanism.

### Layer 5 — In-process load and chaos suites

Project: `Delta.LoadAndChaos.Tests`

Deterministic assertions for:

- high-load latency guardrail (percentile ceiling),
- risk outage releases locks,
- slow dependency deadline fallback,
- Redis limiter failure fallback,
- 5k stream event flood with poison pills,
- noisy-neighbor rate isolation,
- 50k row validation throughput.

These tests are intentionally environment-tolerant for CI but still catch orchestration
regressions.

## The layer that is not offline — live stack tests

What offline tests cannot prove:

- PostgreSQL locking and query plans,
- Kafka broker/producer/consumer group behavior,
- Redis Lua scripts against a server,
- ClickHouse/Scylla wire compatibility,
- network latency and timeouts,
- container resource limits and startup.

For those, use:

```bash
docker compose up -d
REQUESTS=1000 ./tests/load-test.sh
K6=true REQUESTS=10000 ./tests/load-test.sh
```

Treat live results as evidence records with environment details.

## Isolation techniques that keep tests deterministic

| Technique | Use |
| :--- | :--- |
| Interface substitution (`NSubstitute`) | Control downstream failures/latency |
| TaskCompletionSource gates | Hold a request in-flight to test `409` conflict |
| In-memory KV | Deterministic cache/idempotency without Redis |
| SQLite shared connection / temp file | EF model and SQL flow without Postgres |
| Fixed `TimeProvider` | Deterministic rate-limit windows and TTL behavior |
| Configuration defaults | Disable Kafka/ClickHouse/Scylla/Quartz persistence |

## Testing anti-patterns

| Anti-pattern | Problem | Alternative |
| :--- | :--- | :--- |
| Testing controllers without ASP.NET pipeline | Misses validation, middleware, JSON | `WebApplicationFactory` |
| Using real `HttpClient` in service tests | Network flakiness | Substitute client interfaces |
| Reusing one `DbContext` across parallel tasks | Race and tracking bugs | `IDbContextFactory`/new context |
| Asserting SQLite plans prove Postgres performance | False confidence | Explicit Postgres evidence |
| Sleeping fixed durations for concurrency tests | Flaky and slow | Task gates/polling with timeout |
| Only happy-path tests | Failures leak | Include conflict, timeout, invalid input, outage |

## Prove it

```bash
dotnet restore Delta.slnx --locked-mode
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

Run one module while iterating:

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

## Design-defense questions

1. Why is `WebApplicationFactory` more valuable than direct controller unit tests?
2. What exactly does an architecture test protect that a code review does not?
3. When does SQLite give false confidence about production behavior?
4. How would you test a request that must remain in-flight while a duplicate arrives?
5. Why keep chaos tests deterministic instead of using real container failures in CI?
6. Which tests would you add first when onboarding a new service?

## Next reading

- [Series 0, Part 7 — Run and Test Locally Without Docker](../series-0-building-production-dotnet10-service/part-07-run-and-test-locally.md)
- [Series 4, Part 2 — Build Guardrails and Supply Chain](part-02-build-guardrails-and-supply-chain.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
