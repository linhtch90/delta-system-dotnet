# Delta System — .NET 10 Cloud-Native Transaction, Risk & Telemetry Platform

**Delta System** is a production-grade, idiomatic **C# 14 / .NET 10** implementation of a
multi-tenant real-time financial transaction platform, architecturally and behaviorally
cloned from [Project Ariel](https://github.com/linhtch90/ariel-system) (Java 25 / Spring
Boot 4.1.2) and rebuilt on the .NET ecosystem.

The design stays faithful to the original service boundaries, HTTP contracts, consistency
invariants, and operational topology, while every implementation choice follows modern
.NET 10 practice: classic ASP.NET Core **controller classes** (no minimal APIs for
business endpoints), explicit composition, `AsyncLocal` context propagation, EF Core 10,
typed `HttpClient` resilience, OpenTelemetry .NET, and **Quartz.NET 4** for clustered batch
orchestration.

---

## 1. Why Delta System Exists

Modern payment platforms such as Stripe, Adyen, and Braintree solve the same hard problems:

- **Zero double-charging** when mobile clients retry over flaky networks.
- **Risk evaluation before any balance mutation** under a strict deadline.
- **Atomic ledger writes + event emission** without dual-write failure modes.
- **CQRS read isolation** so merchant dashboards never degrade live checkouts.
- **High-volume batch ingestion and EOD reconciliation** across millions of rows.

Delta System preserves those invariants in a clean, extensible, open-source .NET codebase:

| Layer | Technology |
| :--- | :--- |
| Runtime | .NET 10 (LTS), C# 14 |
| Web | ASP.NET Core controllers, RFC 9457 problem details |
| Context | `AsyncLocal<T>` request context + correlation middleware |
| HTTP clients | `IHttpClientFactory`, `Microsoft.Extensions.Http.Resilience` (Polly v8) |
| Persistence | EF Core 10, Npgsql 10, SQLite for offline/test parity |
| Caching | Two-tier near cache (`IMemoryCache` L1 + StackExchange.Redis L2) |
| Idempotency / rate limiting | Atomic Redis primitives with in-memory fallbacks |
| Messaging | Confluent.Kafka producer/consumer, transactional outbox relay |
| Batch | Quartz.NET 4 (in-memory or PostgreSQL clustered `AdoJobStore`) |
| Observability | OpenTelemetry .NET (OTLP traces/metrics/logs), health probes |
| Testing | xUnit, `WebApplicationFactory`, NSubstitute, architecture + chaos suites |

---

## 2. Architecture at a Glance

```text
                        ┌─────────────────────────────────────────────┐
 Clients ──────────────►│ Delta.EdgeGateway :8080                     │
                        │ rate limit → route → propagate context      │
                        └───────┬─────────────────┬───────────────────┘
                                │                 │
                    ┌───────────▼──────┐  ┌───────▼──────────────┐
                    │ Ingestion :8081  │  │ Query :8085          │
                    │ idempotency +    │  │ CQRS read model +    │
                    │ fast-path router │  │ two-tier near cache  │
                    └───┬──────────┬───┘  └───────▲──────────────┘
                        │          │              │
             ┌──────────▼───┐ ┌────▼─────────┐    │
             │ Risk :8082   │ │ Ledger :8083 │    │
             │ 3-factor     │ │ ACID + outbox│    │
             │ evaluation   │ └──────┬───────┘    │
             └──────────────┘        │            │
                                     ▼            │
                       outbox_events → Kafka      │
                       delta.transactions.validated│
                                     │            │
                         ┌───────────▼──────────┐ │
                         │ StreamProcessor :8084│──┘
                         │ micro-batch fan-out  │
                         │ ClickHouse / Scylla /│
                         │ Redis invalidation   │
                         └──────────────────────┘

   Delta.BatchProcessor :8086 (Quartz.NET 4)
   ├─ bulkTransactionIngestionJob      (partitioned keyset ingestion)
   ├─ dailySettlementReconciliationJob (UTC 00:15 cron trigger)
   └─ outboxHousekeepingJob            (UTC 02:00 cron trigger)
```

Detailed diagrams and rationale live in
[`docs/architecture/architecture-deep-dive.md`](docs/architecture/architecture-deep-dive.md)
and the [ADRs](docs/adr/).

### Service Catalog

| Service | Project | Port | Responsibility |
| :--- | :--- | :---: | :--- |
| Edge Gateway | `Delta.EdgeGateway` | 8080 | Public API routing, tenant rate limiting, downstream resilience |
| Ingestion | `Delta.IngestionService` | 8081 | Idempotency barrier and fast-path orchestration |
| Risk Engine | `Delta.RiskEngine` | 8082 | Deadline-bounded parallel risk decisioning |
| Ledger | `Delta.LedgerService` | 8083 | ACID balance mutation, immutable entries, outbox staging |
| Stream Processor | `Delta.StreamProcessor` | 8084 | Kafka consumer, micro-batching, polyglot analytics sinks |
| Query | `Delta.QueryService` | 8085 | CQRS analytics API backed by ClickHouse/Scylla and near cache |
| Batch Processor | `Delta.BatchProcessor` | 8086 | Quartz.NET 4 scheduled and on-demand batch jobs |

### Shared Libraries

| Library | Responsibility |
| :--- | :--- |
| `Delta.Common.Domain` | Immutable contracts, `RequestContext`, JSON metadata, domain errors |
| `Delta.Observability` | Correlation middleware, exception → ProblemDetails, OTel, resilience defaults |
| `Delta.Cache` | Near cache, pub/sub invalidation, idempotency, fixed-window rate limiting |
| `Delta.Outbox` | Outbox entity/config, mandatory-transaction publisher, relay worker, Kafka producer |

---

## 3. The Four Non-Negotiable Invariants

1. **Zero double-charging** — the same `(tenantId, Idempotency-Key)` executes the ledger
   mutation at most once and replays the original receipt with `idempotentReplay = true`
   and `HTTP 200`.
2. **Risk before mutation** — only `RiskDecision.Approved` may reach the ledger. Rejected
   and manual-review decisions never touch account balances.
3. **Atomic ledger + event emission** — every committed ledger entry has a matching outbox
   event in the same ACID transaction; no direct Kafka sends inside business transactions.
4. **Read queries never degrade live checkouts** — analytics traffic never runs heavy
   aggregations against the live ledger tables.

These invariants are documented in depth in
[`docs/developer-guide/02-business-domain-and-scenarios.md`](docs/developer-guide/02-business-domain-and-scenarios.md)
and enforced by tests.

---

## 4. Quick Start

### Prerequisites

| Tool | Version | Check |
| :--- | :--- | :--- |
| .NET SDK | 10.0.x (pinned in `global.json`) | `dotnet --version` |
| Docker + Compose | Latest | `docker compose version` |
| k6 *(optional)* | Latest | `k6 version` |

### Build and Test (No Docker Required)

All unit, integration, architecture, and chaos tests run offline using SQLite, in-memory
caches, and deterministic stubs.

```bash
dotnet restore Delta.slnx --locked-mode
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

Run a single project while iterating:

```bash
dotnet test tests/Delta.RiskEngine.Tests/Delta.RiskEngine.Tests.csproj -c Release
```

### Run the Infrastructure Stack

```bash
docker compose up -d
```

Starts PostgreSQL 17, Valkey/Redis 8, Apache Kafka (KRaft), ScyllaDB, ClickHouse, Loki,
OpenTelemetry Collector, Prometheus, and Grafana.

### Run the Services

Each service inherits default ports from the original design when launched directly:

```bash
ASPNETCORE_URLS=http://localhost:8080 dotnet run --project services/Delta.EdgeGateway
ASPNETCORE_URLS=http://localhost:8081 dotnet run --project services/Delta.IngestionService
ASPNETCORE_URLS=http://localhost:8082 dotnet run --project services/Delta.RiskEngine
ASPNETCORE_URLS=http://localhost:8083 dotnet run --project services/Delta.LedgerService
ASPNETCORE_URLS=http://localhost:8084 dotnet run --project services/Delta.StreamProcessor
ASPNETCORE_URLS=http://localhost:8085 dotnet run --project services/Delta.QueryService
ASPNETCORE_URLS=http://localhost:8086 dotnet run --project services/Delta.BatchProcessor
```

In containers, services listen on `8080` internally and are mapped to the original host
ports by `docker-compose.yml`/Kubernetes.

### Smoke and Load Tests

```bash
REQUESTS=1000 ./tests/load-test.sh
K6=true REQUESTS=10000 ./tests/load-test.sh
```

### Container Images

```bash
docker build -f deploy/docker/Dockerfile.dotnet10 \
  --build-arg SERVICE_PROJECT=services/Delta.IngestionService/Delta.IngestionService.csproj \
  -t delta-ingestion-service:local .
```

Images are multi-stage, non-root (chiseled), and publish with ReadyToRun.

---

## 5. API Contract

HTTP paths, JSON field names, status codes, and problem semantics match Project Ariel.
Internal identifiers are rebranded (`delta.*` topics, `delta:*` Redis keys, `delta_*`
databases).

### Edge Gateway (`:8080`)

| Method | Path | Success | Notes |
| :--- | :--- | :---: | :--- |
| `POST` | `/api/v1/transactions` | `202` / `200` | `200` on idempotent replay |
| `GET` | `/api/v1/analytics/tenants/{tenantId}/summary` | `200` | Tenant summary |
| `POST` | `/api/v1/batch/jobs/launch` | `200` / `202` | `200` when completed synchronously |
| `GET` | `/api/v1/batch/executions/{executionId}` | `200` | Execution metadata |

### Direct Service Endpoints

| Service | Method & Path |
| :--- | :--- |
| Ingestion | `POST /api/v1/transactions` |
| Risk | `POST /api/v1/risk/evaluate` |
| Ledger | `POST /api/v1/ledger/entries` |
| Query | `GET /api/v1/analytics/tenants/{tenantId}/summary`, `GET /api/v1/analytics/tenants/{tenantId}/telemetry` |
| Batch | `POST /api/v1/batch/jobs/launch`, `GET /api/v1/batch/executions/{id}`, `GET /api/v1/batch/settlements/{date}` |

### Health Endpoints

Every service exposes `/health`, `/health/live`, and `/health/ready`. Metrics and traces
are exported via OTLP when `Delta:Observability:OtlpEnabled=true`.

### Error Format

All rejections use RFC 9457 `application/problem+json`:

```json
{
  "type": "https://delta.io/errors/idempotency-in-progress",
  "title": "IDEMPOTENCY_IN_PROGRESS",
  "status": 409,
  "detail": "Duplicate request in progress.",
  "errorCode": "IDEMPOTENCY_IN_PROGRESS",
  "correlationId": "…",
  "tenantId": "tenant-acme",
  "timestamp": "2026-12-18T00:00:00Z"
}
```

---

## 6. Repository Map

```text
delta-system-dotnet/
├── Delta.slnx                     # Solution (12 projects)
├── global.json                    # SDK pin with latestFeature roll-forward
├── Directory.Build.props          # Quality, analyzers, deterministic builds, auditing
├── Directory.Packages.props       # Central package management
├── libs/                          # Shared platform libraries
├── services/                      # Seven deployable service hosts
├── tests/                         # Per-module tests, architecture, load/chaos, k6
├── deploy/docker|k8s|observability|quartz
├── docker-compose.yml
├── docs/                          # Architecture, developer guides, ADRs
├── .agents/                       # AI coding agent rules and skills
├── .github/workflows/ci.yml
├── AGENTS.md / CLAUDE.md
├── CONTRIBUTING.md / SECURITY.md / CHANGELOG.md
└── THIRD-PARTY-NOTICES.md
```

### Commit and Review Model

History uses Conventional Commits with atomic, independently green commits. Review any
step with `git show <sha>`; the commits follow the order of implementation: bootstrap and
standards → shared libraries → fast-path services → streaming/query/batch → tests →
deployment → CI → documentation.

---

## 7. Documentation Index

| Document | Purpose |
| :--- | :--- |
| [01 — Onboarding & Quick-Start](docs/developer-guide/01-onboarding-and-quickstart.md) | Toolchain, repository map, local runs |
| [02 — Business Domain & Scenarios](docs/developer-guide/02-business-domain-and-scenarios.md) | Glossary, invariants, 5 traced scenarios |
| [03 — .NET 10 Codebase Tour](docs/developer-guide/03-dotnet10-codebase-tour.md) | Solution layout and .NET idioms |
| [04 — Extending & Maintaining](docs/developer-guide/04-extending-and-maintaining-guide.md) | How to add endpoints, clients, jobs, tests |
| [05 — System Design & ADRs](docs/developer-guide/05-system-design-architecture-and-adrs.md) | Architecture decisions in context |
| [06 — Performance, Load & Chaos](docs/developer-guide/06-performance-load-and-chaos-testing.md) | Benchmarks, chaos scenarios, latency targets |
| [07 — Batch Processing with Quartz.NET](docs/developer-guide/07-high-performance-batch-processing.md) | Scheduling, partitioning, checkpoints, DLQ |
| [Implementation Plan](docs/implementation_plan.md) | Phased delivery plan and parity checklist |
| [ADR-0001](docs/adr/0001-dotnet10-architecture-and-platform-mapping.md) | .NET 10 platform mapping |
| [ADR-0002](docs/adr/0002-quartz-net-batch-orchestration.md) | Quartz.NET 4 batch orchestration |
| [Architecture Deep Dive](docs/architecture/architecture-deep-dive.md) | End-to-end design narrative |

---

## 8. Testing Strategy

| Suite | What it proves |
| :--- | :--- |
| Per-module tests | Business rules, controllers, JSON contracts, schema setup |
| `Delta.Architecture.Tests` | Controller-only API style, domain immutability, service isolation |
| `Delta.LoadAndChaos.Tests` | 10k concurrent transactions, risk outage, slow dependency deadline, Redis fallback, 5k stream flood, noisy-neighbor rate limits, 50k bulk validation throughput |
| `tests/load-test.sh` / `tests/k6` | Against a running stack: throughput, failure rate, P95/P99 thresholds |

---

## 9. Differences from Project Ariel

| Aspect | Project Ariel | Delta System |
| :--- | :--- | :--- |
| Language / runtime | Java 25 / Spring Boot 4.1.2 | C# 14 / .NET 10 |
| HTTP API style | `@RestController` | `[ApiController]` controller classes |
| Request context | `ScopedValue` | `AsyncLocal<RequestContext>` scope |
| Structured concurrency | `StructuredTaskScope` | `Task.WhenAll` + linked deadline token |
| Batch scheduling | Spring Batch 6 + K8s CronJob | Quartz.NET 4 (clustered store, UTC cron triggers) |
| Database migrations | Flyway | EF Core model + EnsureCreated for local/test; schema per service |
| Build & package | Gradle JARs | MSBuild solution + NuGet lock files + container images |
| Profiling | JFR / ZGC labs | `dotnet-trace` / `dotnet-counters` |
| Internal identifiers | `ariel.*` | `delta.*` (HTTP contracts unchanged) |

Full rationale: [ADR-0001](docs/adr/0001-dotnet10-architecture-and-platform-mapping.md) and
[ADR-0002](docs/adr/0002-quartz-net-batch-orchestration.md).

---

## 10. License

MIT. Original architectural and behavioral design credit belongs to
[Project Ariel](https://github.com/linhtch90/ariel-system). See [LICENSE](LICENSE) and
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
