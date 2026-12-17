# 03 — .NET 10 Codebase Tour

This guide maps Project Ariel's Java 25 / Spring Boot concepts onto the Delta System .NET 10
implementation and walks the important files.

---

## 1. Solution Layout

`Delta.slnx` contains 24 projects:

- 4 shared libraries (`libs/`)
- 7 service hosts (`services/`)
- 13 test projects (`tests/`)

Build settings come from `Directory.Build.props` (nullable, analyzers, warnings-as-errors,
deterministic builds, NuGet audit, lock files, Central Package Management). Package versions
are declared once in `Directory.Packages.props`; each project commits a `packages.lock.json`.

---

## 2. Platform Library Tour

### `Delta.Common.Domain`

- `RequestContext.cs` — immutable correlation/tenant/idempotency context.
- `RequestContextHolder.cs` — `AsyncLocal<RequestContext>` with `BeginScope` and
  `CallWithAsync`.
- `TransactionContracts.cs`, `RiskContracts.cs`, `LedgerContracts.cs`, `BatchContracts.cs`.
- `RiskContracts.cs` + `RiskDecisionJsonConverter.cs` — sealed record hierarchy serialized
  with a `status` discriminator in both directions, regardless of static or runtime type.
- `DeltaJson.cs` / `DeltaJsonContext.cs` — shared `JsonSerializerOptions` with source-generated
  metadata and a reflection fallback.
- `Errors.cs` — `DeltaBusinessException` and `DownstreamProblemException`.

### `Delta.Observability`

- `CorrelationMiddleware` — reads/propagates `X-Correlation-Id`, `X-Tenant-Id`,
  `Idempotency-Key`, echoes response headers, opens logging scope and activity tags.
- `CorrelationPropagationHandler` — adds missing headers to outbound `HttpClient` calls.
- `DeltaProblemDetailsExceptionHandler` — maps business, downstream, Polly circuit-breaker,
  rate-limiter, timeout, and request exceptions to RFC 9457 problems.
- `DeltaObservabilityExtensions.AddDeltaObservability(serviceName)` — registers problem
  details, MVC JSON options, model-state validation problems, OTLP tracing/metrics/logging
  (when enabled), and health checks. Also registers controllers so every service gets the
  same pipeline.
- `DeltaResilienceExtensions.AddDeltaResilience(...)` — standard resilience handler with
  retries disabled by default for money-mutating POSTs.

### `Delta.Cache`

- `IDistributedKV` with `RedisDistributedKV` (Lua scripts) and `InMemoryDistributedKV`.
- `IIdempotencyService` with `DistributedIdempotencyService` and `InProcessIdempotencyService`.
- `TwoTierNearCache` — L1 `IMemoryCache`, L2 distributed KV, single-flight coalescing,
  optional pub/sub invalidation, metrics counters.
- Fixed-window rate limiter (`EvaluateFixedWindowAsync`).

### `Delta.Outbox`

- `OutboxEventEntity` with factory and payload deserialization.
- `TransactionalOutboxPublisher` enforcing an active transaction.
- `OutboxRelayWorker` (`BackgroundService` + `PeriodicTimer`) and
  `OutboxRelayCoordinator` with PostgreSQL `FOR UPDATE SKIP LOCKED` claiming.
- `KafkaDeltaMessageProducer` (acks-all, idempotence, headers) and `KafkaOutboxSink`.
- `OutboxModelBuilderExtensions.ConfigureDeltaOutbox`.

---

## 3. Service Tour

Each service keeps the same shape:

```text
Program.cs        # composition root, DI, controllers, health, startup
Controllers/      # classic [ApiController] classes with attribute routes
Services/ | UseCases/ | Clients/ | Sinks/ | Adapters/
appsettings.json
```

### `Delta.RiskEngine`

- `ParallelRiskEvaluationService` runs velocity, tenant rule, and anomaly factors with
  `Task.WhenAll` under a linked `CancellationTokenSource` deadline (default 50 ms). Timeout
  or degraded cache returns `ManualReviewRequired` with a fallback queue.
- `RiskEvaluationController` exposes `POST /api/v1/risk/evaluate`.

### `Delta.LedgerService`

- `LedgerDbContext` maps `account_balances`, `ledger_entries`, and the shared outbox table.
  `Version` is a concurrency token.
- `LedgerCommandService` opens a transaction, applies the balance movement, inserts the
  entry, stages the outbox event, commits, and maps duplicate keys or concurrency conflicts
  to `409` business errors.
- `LedgerController` exposes `POST /api/v1/ledger/entries`.

### `Delta.IngestionService`

- `IngestionOrchestrationUseCase` performs idempotency lookup → acquire → risk → decision
  switch → ledger → complete. Failures release the lock.
- `HttpRiskEngineClient` and `HttpLedgerServiceClient` use typed `HttpClient` + resilience
  (no retries).
- `IngestionController` maps replay to `200`, new accepted work to `202`.

### `Delta.EdgeGateway`

- `TenantTokenBucketRateLimiter` consumes tenant tokens through `IDistributedKV` fixed
  windows and falls back to an in-process bucket when Redis fails.
- `EdgeGatewayController` sets `X-RateLimit-Remaining`, routes to ingestion/query/batch
  clients, and propagates downstream problem statuses.
- Contrasts with Java with a **true token-bucket abstraction in the cache library**; wire
  behavior preserves capacity, window, key prefix, and 429 error code.

### `Delta.StreamProcessor`

- `ValidatedTransactionStreamProcessor` validates payloads, quarantines poison pills,
  micro-batches with `Chunk`, and fans out to sinks under a 5 s linked deadline.
- `PolyglotAnalyticsSink` writes to optional ClickHouse and Scylla clients and degrades to
  local buffers when they are unavailable; invalidates near-cache entries per tenant.
- `ValidatedTransactionKafkaConsumer` is a `BackgroundService` that only runs when
  `Delta:Stream:KafkaListenerAutoStartup=true`, using manual offset commits.
- `ValidatedTransactionKafkaConsumer` replaces `@KafkaListener`; production ports keep the
  same topic/group names with a `delta` prefix.

### `Delta.QueryService`

- `AnalyticsQueryService` caches summaries through `ITwoTierNearCache` and falls back to a
  seeded projection if ClickHouse is missing or fails; clamps Scylla telemetry limits.
- `ClickHouseOlapQueryClient` sends the parameterized query with `param_tenantId`.
- `AnalyticsQueryController` exposes summary and telemetry endpoints.

### `Delta.BatchProcessor`

- `BatchJobOrchestrationService` creates execution metadata, stages inline items in
  deterministic FNV-1a buckets, schedules Quartz jobs, and optionally waits briefly for
  synchronous completion.
- `BulkTransactionPartitionJob`, `DailySettlementJob`, `OutboxHousekeepingJob` are typed
  `IJob<T>` implementations.
- `BatchStagingItemEntity` reader uses keyset pagination and persisted `last_seen_seq`.
- `DailySettlementRunner` and `OutboxHousekeepingRunner` use `Parallel.ForEachAsync` with
  deadline/consume logic and SQL for upsert/archive/prune.
- `BatchJobController` exposes launch, execution status, and settlement reports.

---

## 4. Java → .NET Mapping Highlights

| Java construct | .NET equivalent |
| :--- | :--- |
| `@RestController` | `[ApiController]` + `ControllerBase` |
| `ScopedValue` | `AsyncLocal<RequestContext>` scope |
| `StructuredTaskScope` with timeout | `Task.WhenAll` + linked `CancellationTokenSource` |
| `Gatherers.windowFixed` | `Chunk(size)` / explicit windows |
| `record` / sealed interface | `record` and sealed record hierarchies |
| `BigDecimal` | `decimal` (precision 19,4 in EF) |
| `Instant` | `DateTimeOffset` + `TimeProvider` |
| `RestClient` + Resilience4j | typed `HttpClient` + `Microsoft.Extensions.Http.Resilience` |
| JPA / JDBC / Flyway | EF Core 10 + Npgsql / raw SQL / model schema |
| `@Transactional` | `BeginTransactionAsync` and `SaveChangesAsync` with explicit commit |
| `@KafkaListener` | `BackgroundService` + `IConsumer` |
| Spring Batch | Quartz.NET 4 + thin batch execution layer (ADR-0002) |
| JFR / ZGC | `dotnet-trace`, `dotnet-counters`, Server GC / ReadyToRun |

---

## 5. Configuration Summary

| Setting | Where | Default |
| :--- | :--- | :--- |
| `Delta:Observability:OtlpEnabled` | `DeltaObservabilityExtensions` | `false` |
| `Delta:Risk:DeadlineMs` | Risk Engine | `50` |
| `Delta:Gateway:RateLimit:BurstCapacity` | Gateway | `5000` |
| `Delta:Stream:MicroBatchSize` | Stream Processor | `100` |
| `Delta:Stream:KafkaListenerAutoStartup` | Stream Processor | `false` |
| `Delta:ClickHouse:Enabled` | Stream/Query | `false` |
| `Delta:Scylla:Enabled` | Stream/Query | `false` |
| `Delta:Batch:RecurringEnabled` | Batch | `true` |
| `Delta:Batch:Quartz:PersistentEnabled` | Batch | `false` |
| `Delta:Batch:SkipLimit` | Batch | `100` |
| `Delta:Batch:Housekeeping:RetentionDays` | Batch | `7` |

Environment variables and appsettings follow .NET's double-underscore convention, e.g.
`Delta__Batch__RecurringEnabled=false`.

Continue with [04 — Extending & Maintaining](04-extending-and-maintaining-guide.md).
