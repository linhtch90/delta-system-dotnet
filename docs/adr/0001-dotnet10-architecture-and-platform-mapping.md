# ADR-0001: .NET 10 architecture and framework mapping for Delta System

- **Status:** Accepted
- **Date:** 2026-12-18
- **Decision owners:** Delta System maintainers
- **Related:** ADR-0002 (Quartz.NET batch orchestration)

## Context

Delta System is a behavioral and architectural clone of Project Ariel, an
event-driven financial transaction platform originally built on Java 25,
Spring Boot 4, Spring Batch, Gradle, and a polyglot persistence stack. The
clone must preserve the original service boundaries, HTTP contracts, ports,
consistency invariants, and operational characteristics while being an
idiomatic, production-grade .NET 10 codebase.

The clone must use classic ASP.NET Core controllers rather than minimal APIs.

## Decision

### Solution shape

- Target `net10.0` (LTS), C# 14, and SDK 10.0.x pinned in `global.json`.
- Keep the original 12-module decomposition: four shared libraries, seven
  service hosts, and a verification suite. Test projects mirror source modules.
- Use `Delta` as the namespace and project prefix.
- Enforce quality through `Directory.Build.props`, central package management
  in `Directory.Packages.props`, lock files, `.editorconfig`, nullable
  reference types, analyzers, and warnings-as-errors.

### HTTP and contracts

- All business endpoints live in `[ApiController]`/`ControllerBase` classes
  under each service's `Controllers` folder. Minimal API route handlers
  (`MapGet`, `MapPost`, etc.) are not used for business endpoints.
- Preserve original paths, JSON property names, status codes, and problem
  semantics. Rebrand internal infrastructure identifiers from `ariel` to
  `delta` (`delta.*` Kafka topics, `delta:*` Redis keys, `delta_*` databases).
- Serialize with `System.Text.Json` and source-generated metadata
  (`DeltaJsonContext`) with a reflection fallback for extensibility.
- Return RFC 9457 problem responses via `AddProblemDetails`,
  `IExceptionHandler`, and a custom invalid-model-state factory.

### Request context and resilience

- Replace Java `ScopedValue` with an immutable `RequestContext` stored in
  `AsyncLocal<T>` through a disposable scope. It flows across `await` and
  `Task.WhenAll` and is cleaned up deterministically.
- Propagate `X-Correlation-Id`, `X-Tenant-Id`, and `Idempotency-Key` with a
  `DelegatingHandler`.
- Replace Spring/Resilience4j clients with typed `HttpClient` clients built by
  `IHttpClientFactory` and `Microsoft.Extensions.Http.Resilience` (Polly v8).
  Retries are disabled for money-mutating POST calls; circuit breakers,
  concurrency limiters, and timeouts remain enabled.
- Replace `StructuredTaskScope` with `Task.WhenAll` plus a linked
  `CancellationTokenSource` deadline. Failure/timeout degradation behavior is
  identical: fall back to a manual-review decision.

### Data and messaging

- Replace JDBC/JPA and Flyway with EF Core 10, Npgsql, and EF migrations per
  bounded schema (`ledger`, `batch`). Raw SQL is retained for
  `FOR UPDATE SKIP LOCKED`, bulk upserts, keyset pagination, and archival.
- Keep the transactional outbox pattern: an `OutboxEventEntity` is written in
  the same EF transaction as the domain mutation, and a `BackgroundService`
  relays unpublished rows with `SKIP LOCKED` using a Confluent.Kafka producer
  configured with `Acks=All` and idempotence.
- Replace Spring Kafka listener with a `BackgroundService` consumer using
  manual commits, `Chunk()` micro-batching, and parallel sink fan-out.
- Replace `BigDecimal` with `decimal(19,4)`, `Instant` with
  `DateTimeOffset`/`TimeProvider`, and Java sealed interfaces with C# records
  and pattern matching.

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
  Prometheus scraping the collector's exporter endpoint as in the original
  deployment.
- Expose `/health`, `/health/live`, and `/health/ready` instead of Spring
  Actuator endpoints. Metrics remain available through OTLP/Prometheus.
- Run services on ASP.NET Core Kestrel with graceful shutdown, non-root
  chiseled .NET container images, and `PublishReadyToRun`.
- Replace JFR/GC labs with `dotnet-trace` and `dotnet-counters` guidance.

### Testing

- Use xUnit, `WebApplicationFactory<Program>`, NSubstitute, SQLite-backed
  offline integration tests, and optional Testcontainers for external
  dependencies.
- Include architecture governance tests, in-process high-load and batch
  benchmarks, backpressure tests, and chaos/fallback tests.
- Keep tests deterministic when Docker/compose infrastructure is unavailable.

## Consequences

- The codebase is idiomatic .NET rather than mechanical Java translation.
- Behavioral parity is protected by integration tests and documented mapping.
- Some Java platform features (Spring Batch, `ScopedValue`,
  `StructuredTaskScope`, Resilience4j annotations) are replaced by explicit
  .NET composition, with the trade-offs recorded in ADR-0002 and source
  documentation.
