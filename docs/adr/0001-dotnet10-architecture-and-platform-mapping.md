# ADR-0001: .NET 10 architecture and platform choices for Delta System

- **Status:** Accepted
- **Date:** 2026-12-18
- **Decision owners:** Delta System maintainers
- **Related:** ADR-0002 (Quartz.NET batch orchestration)

## Context

Delta System is an event-driven, multi-tenant financial transaction platform
running on .NET 10 with ASP.NET Core, EF Core, Redis, Kafka, Quartz.NET, and a
polyglot analytics store. The architecture must preserve its service
boundaries, HTTP contracts, consistency invariants, and operational
characteristics while staying an idiomatic, production-grade .NET codebase.

Business endpoints must use classic ASP.NET Core controllers rather than minimal APIs.

## Decision

### Solution shape

- Target `net10.0` (LTS), C# 14, and SDK 10.0.x pinned in `global.json`.
- Keep the established module decomposition: four shared libraries, seven
  service hosts, and a verification suite. Test projects mirror source modules.
- Use `Delta` as the namespace and project prefix.
- Enforce quality through `Directory.Build.props`, central package management
  in `Directory.Packages.props`, lock files, `.editorconfig`, nullable
  reference types, analyzers, and warnings-as-errors.

### HTTP and contracts

- All business endpoints live in `[ApiController]`/`ControllerBase` classes
  under each service's `Controllers` folder. Minimal API route handlers
  (`MapGet`, `MapPost`, etc.) are not used for business endpoints.
- Preserve stable HTTP paths, JSON property names, status codes, and problem
  semantics. Use the `delta` namespace for internal infrastructure identifiers
  (`delta.*` Kafka topics, `delta:*` Redis keys, `delta_*` databases).
- Serialize with `System.Text.Json` and source-generated metadata
  (`DeltaJsonContext`) with a reflection fallback for extensibility.
- Return RFC 9457 problem responses via `AddProblemDetails`,
  `IExceptionHandler`, and a custom invalid-model-state factory.

### Request context and resilience

- Use an immutable `RequestContext` stored in `AsyncLocal<T>` through a
  disposable scope. It flows across `await` and `Task.WhenAll` and is cleaned
  up deterministically.
- Propagate `X-Correlation-Id`, `X-Tenant-Id`, and `Idempotency-Key` with a
  `DelegatingHandler`.
- Build typed `HttpClient` clients with `IHttpClientFactory` and
  `Microsoft.Extensions.Http.Resilience` (Polly v8). Retries are disabled for
  money-mutating POST calls; circuit breakers, concurrency limiters, and
  timeouts remain enabled.
- Run parallel fan-out with `Task.WhenAll` plus linked `CancellationTokenSource`
  deadlines. On failure or timeout, risk evaluation degrades to a manual-review
  decision and stream batches keep offsets uncommitted.

### Data and messaging

- Use EF Core 10 with Npgsql and bounded schemas (`ledger`, `batch`). Raw SQL
  handles `FOR UPDATE SKIP LOCKED`, bulk upserts, keyset pagination, and archival.
- Use the transactional outbox pattern: an `OutboxEventEntity` is written in
  the same EF transaction as the domain mutation, and a `BackgroundService`
  relays unpublished rows with `SKIP LOCKED` using a Confluent.Kafka producer
  configured with `Acks=All` and idempotence.
- Consume Kafka events in a `BackgroundService` with manual commits, `Chunk()`
  micro-batching, and parallel sink fan-out.
- Model money with `decimal(19,4)`, time with `DateTimeOffset`/`TimeProvider`,
  and domain decisions with sealed record hierarchies and pattern matching.

### Caching and Redis primitives

- Keep a two-tier near cache: `IMemoryCache` L1 + StackExchange.Redis L2,
  single-flight loader coalescing, and optional Redis Pub/Sub L1 invalidation.
- Keep Redis Lua scripts for idempotency locking and distributed token-bucket
  rate limiting, with deterministic in-process fallbacks for partial outages
  and offline tests.
- Expose cache and idempotency behavior through interfaces so tests can inject
  fault and latency scenarios without a Redis server.

### Observability and operations

- Use OpenTelemetry .NET for traces, metrics, and logs over OTLP, with
  Prometheus scraping the collector's exporter endpoint.
- Expose `/health`, `/health/live`, and `/health/ready`. Metrics and traces are
  available through OTLP, the collector, and Prometheus.
- Run services on ASP.NET Core Kestrel with graceful shutdown, non-root
  chiseled .NET container images, and `PublishReadyToRun`.
- Document diagnostics with `dotnet-trace` and `dotnet-counters`.

### Testing

- Use xUnit, `WebApplicationFactory<Program>`, NSubstitute, SQLite-backed
  offline integration tests, and optional Testcontainers for external
  dependencies.
- Include architecture governance tests, in-process high-load and batch
  benchmarks, backpressure tests, and chaos/fallback tests.
- Keep tests deterministic when Docker/compose infrastructure is unavailable.

## Consequences

- The codebase is idiomatic .NET with explicit composition and clear service
  boundaries.
- Behavioral correctness is protected by integration, architecture, and chaos
  tests.
- Batch scheduling and cluster coordination are handled by Quartz.NET, with
  batch data semantics kept explicit in the service (ADR-0002).
