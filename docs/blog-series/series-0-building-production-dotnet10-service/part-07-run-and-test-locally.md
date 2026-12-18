---
title: "Run and Test the Whole Stack Locally Without Docker"
series: "series-0-building-production-dotnet10-service"
part: 7
level: "beginner"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["local-development"]
prerequisites: ["series-0/part-06"]
code_refs: ["tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs", "tests/Delta.Architecture.Tests/ArchitectureTests.cs", "tests/load-test.sh", "tests/k6/delta-scale.js", "docker-compose.yml"]
tests: ["tests/Delta.LedgerService.Tests/LedgerServiceTests.cs", "tests/Delta.BatchProcessor.Tests/BatchProcessorTests.cs"]
evidence_commands: ["dotnet test Delta.slnx -c Release --no-build"]
devto_tags: ["dotnet", "testing", "localdevelopment", "docker"]
---

# Run and Test the Whole Stack Locally Without Docker

> A test suite that needs PostgreSQL, Kafka, Redis, ClickHouse, and ScyllaDB running before
> it starts is slow to use and flaky in CI. This article explains Delta System’s offline-first
> testing model and when to bring in the full compose stack.

## TL;DR

- Default tests run with SQLite, in-memory cache/idempotency implementations, and substituted
  interfaces—no Docker required.
- Services default optional dependencies (Kafka consumer, ClickHouse, Scylla, outbox relay)
  to disabled so they start locally.
- Integration tests use `WebApplicationFactory<Program>` for real HTTP pipelines with
  explicit service replacement.
- The full stack is available through `docker compose` when you want live end-to-end runs.
- A slow, always-on environment is not a substitute for focused, deterministic tests.

## Two goals, two modes

Local development has two distinct jobs:

| Job | Optimize for | Mode |
| :--- | :--- | :--- |
| Fast feedback while editing | Seconds, determinism, no flakiness | Offline test suite |
| Confidence in integration behavior | Real brokers, databases, wire protocols | Compose stack + smoke/load scripts |

Trying to make one mode do both usually produces slow tests that still miss production
details.

## Offline defaults in services

Services default optional features off:

- `Delta:Stream:KafkaListenerAutoStartup` defaults to `false`.
- `Delta:ClickHouse:Enabled` and `Delta:Scylla:Enabled` default to `false`.
- `Delta:Outbox:RelaysEnabled` defaults to `false` unless configured.
- `Delta:Batch:Quartz:PersistentEnabled` defaults to `false` (Quartz in-memory store).
- Cache and idempotency use `InMemoryDistributedKV` when no Redis implementation is wired.

This lets you start a service with `dotnet run` and exercise HTTP endpoints immediately. It
also prevents tests from waiting on absent brokers.

## SQLite test patterns

### Pattern 1: shared in-memory connection

Ledger tests open one SQLite connection and reuse it across the test host:

```csharp
private readonly SqliteConnection _connection = new("Data Source=:memory:");

protected override void ConfigureWebHost(IWebHostBuilder builder)
{
    _connection.Open();
    builder.ConfigureServices(services =>
    {
        services.RemoveAll<DbContextOptions<LedgerDbContext>>();
        services.RemoveAll<LedgerDbContext>();
        services.AddDbContext<LedgerDbContext>(options => options.UseSqlite(_connection));
    });
}
```

The connection stays open for the lifetime of the test host, so the in-memory database is
shared by all scopes. `EnsureCreated` builds the EF model.

### Pattern 2: temporary file database for batch and Quartz jobs

Batch tests use a temporary SQLite file because Quartz jobs and `IDbContextFactory` create
new connections outside the test scope:

```csharp
["ConnectionStrings:Batch"] = $"Data Source={_dbPath};Default Timeout=30",
["Delta:Batch:RecurringEnabled"] = "false",
["Delta:Batch:LaunchSyncWaitMillis"] = "10000",
```

The file is deleted in `DisposeAsync`. `Default Timeout=30` reduces SQLite lock contention
when multiple partition jobs complete concurrently.

### Pattern 3: substitute downstream interfaces, not HTTP

Service-level tests replace downstream client interfaces with substitutes:

```csharp
services.RemoveAll<IRiskEngineClient>();
services.AddSingleton(riskSubstitute);
services.RemoveAll<ILedgerServiceClient>();
services.AddSingleton(ledgerSubstitute);
```

The controller, middleware, JSON binding, validation, and exception handling are all real;
only the remote dependency is controlled. This is where integration bugs in API contracts
are caught.

## `WebApplicationFactory<Program>`

Each service exposes `public partial class Program;` so tests can host it:

```csharp
using var factory = new IngestionFactory(risk, ledger);
using var client = factory.CreateClient();

var response = await client.PostAsJsonAsync("/api/v1/transactions", command);
```

This exercises:

- middleware order (correlation → exception handler → routing),
- model validation and problem details,
- JSON source generation and converters,
- controller status mapping,
- DI wiring.

Tests can also customize configuration with `ConfigureAppConfiguration` and override
registrations with `ConfigureServices`.

## What the offline suite covers

| Suite | Proves |
| :--- | :--- |
| `Delta.Common.Domain.Tests` | Contract normalization and JSON discriminator behavior |
| `Delta.Observability.Tests` | Correlation, problem details, propagation handler |
| `Delta.Cache.Tests` | Idempotency state machine, cache, rate-limit primitives |
| `Delta.Outbox.Tests` | Mandatory transaction, SQLite relay flow |
| `Delta.RiskEngine.Tests` | Risk decisions, validation, timeout fallback |
| `Delta.LedgerService.Tests` | Transaction, concurrency token, duplicate handling |
| `Delta.IngestionService.Tests` | Approved, manual review, rejected, replay, conflict |
| `Delta.EdgeGateway.Tests` | Routing, rate limiting, downstream problem forwarding |
| `Delta.StreamProcessor.Tests` | Micro-batch fan-out, DLQ, sink adapters |
| `Delta.QueryService.Tests` | Cache fallback, adapters, controller |
| `Delta.BatchProcessor.Tests` | Quartz launch, partitions, settlement, housekeeping |
| `Delta.Architecture.Tests` | Controller conventions, dependency direction, injection rules |
| `Delta.LoadAndChaos.Tests` | Load guardrails, chaos invariants, backpressure |

Run everything:

```bash
dotnet restore Delta.slnx --locked-mode
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

## What the offline suite does not cover

Be explicit about gaps:

- PostgreSQL concurrency under real row locks (`SKIP LOCKED`, serialization behavior).
- Kafka broker delivery, rebalance, and producer acknowledgments.
- Redis Lua execution against a real server.
- ClickHouse/ScyllaDB wire behavior and schema semantics.
- Container startup, resource limits, and network latency.

Those require integration or staging environments. Use the compose stack and the load driver
for that.

## Running the live stack

```bash
docker compose up -d
```

Then start services with explicit URLs (or container mapping):

```bash
ASPNETCORE_URLS=http://localhost:8080 dotnet run --project services/Delta.EdgeGateway
ASPNETCORE_URLS=http://localhost:8081 dotnet run --project services/Delta.IngestionService
ASPNETCORE_URLS=http://localhost:8082 dotnet run --project services/Delta.RiskEngine
ASPNETCORE_URLS=http://localhost:8083 dotnet run --project services/Delta.LedgerService
```

Enable external integrations for the services you want to exercise (for example
`KafkaListenerAutoStartup=true`, `Delta__ClickHouse__Enabled=true`), then run a smoke test:

```bash
REQUESTS=1000 ./tests/load-test.sh
```

Or with k6 thresholds:

```bash
K6=true REQUESTS=10000 ./tests/load-test.sh
```

Check health endpoints while the stack runs:

```bash
curl -s http://localhost:8080/health/live
curl -s http://localhost:8083/health/ready
```

## Common testing pitfalls

| Pitfall | Symptom | Fix |
| :--- | :--- | :--- |
| SQLite `:memory:` per connection | Schema exists in one scope, not another | Keep shared connection or use temp file |
| Injecting real `HttpClient` for downstream | Tests depend on network | Substitute the client interface |
| Forgetting `EnsureCreated` | "no such table" errors | Initialize schema in test setup or service startup |
| Relying on SQLite to prove locking | Concurrency bugs slip through | Add PostgreSQL integration tests |
| Running all tests with Docker required | Slow/fragile local loop | Keep defaults offline |
| Reusing one `DbContext` across parallel tests | Race conditions and tracking issues | New scope/context per test |

## Design-defense questions

1. Why is `WebApplicationFactory` better than unit-testing controllers directly?
2. When would you choose a SQLite temp file over an in-memory connection?
3. Which production failures can offline tests never catch?
4. Why do services default optional integrations to disabled?
5. How would you add a Postgres-backed integration suite without breaking the offline loop?
6. What is the difference between a smoke test and a load test in this repository?

## Next reading

- [Series 4, Part 1 — The Zero-Docker Test Pyramid](../series-4-engineering-practice-ai-native/part-01-zero-docker-test-pyramid.md)
- [Onboarding guide](../../developer-guide/01-onboarding-and-quickstart.md)
- [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
