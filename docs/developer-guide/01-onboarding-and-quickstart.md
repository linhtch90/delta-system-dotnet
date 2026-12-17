# 01 — Developer Onboarding & Quick-Start Guide

Welcome to **Delta System**! This guide takes you from a fresh checkout to running, testing, and
understanding the full .NET 10 platform on your workstation in under 10 minutes.

---

## 1. Prerequisites & Local Toolchain

| Tool | Required Version | Why It Is Used | Check Command |
| :--- | :--- | :--- | :--- |
| **.NET SDK** | **10.0.x** (pinned in `global.json`) | Compiler, runtime, MSBuild, test runner | `dotnet --version` |
| **Docker + Docker Compose** | Docker 24+ | Local infrastructure: PostgreSQL 17, Valkey/Redis 8, Kafka KRaft, ScyllaDB, ClickHouse, Loki, OTel Collector, Prometheus, Grafana | `docker compose version` |
| **k6** *(optional)* | Latest | Scripted load benchmarks | `k6 version` |
| **PlantUML + Graphviz** *(optional)* | Recent | Render `.puml` diagrams in `docs/architecture/` | `plantuml -version` |

The SDK is pinned through `global.json` with `rollForward: latestFeature` so a 10.0.x SDK
is required.

---

## 2. Repository Map

```text
delta-system-dotnet/
├── Delta.slnx                         # Solution: 4 libs + 7 services + 13 test projects
├── global.json                        # .NET SDK pin
├── Directory.Build.props              # Nullable, analyzers, warnings-as-errors, deterministic builds
├── Directory.Packages.props           # Central Package Management (single version source)
├── NuGet.config                       # Source mapping to nuget.org
├── libs/
│   ├── Delta.Common.Domain/           # Records, RequestContext, errors, source-gen JSON
│   ├── Delta.Observability/           # Correlation, ProblemDetails, OTel, resilience defaults
│   ├── Delta.Cache/                   # Near cache, pub/sub, idempotency, Lua primitives
│   └── Delta.Outbox/                  # Outbox entity, publisher, relay worker, Kafka producer
├── services/
│   ├── Delta.EdgeGateway/             # :8080 API gateway, rate limiting, routing
│   ├── Delta.IngestionService/        # :8081 idempotency + fast-path orchestration
│   ├── Delta.RiskEngine/              # :8082 parallel risk evaluation
│   ├── Delta.LedgerService/           # :8083 ACID ledger + outbox
│   ├── Delta.StreamProcessor/         # :8084 Kafka consumer + polyglot sinks
│   ├── Delta.QueryService/            # :8085 CQRS analytics read model
│   └── Delta.BatchProcessor/          # :8086 Quartz.NET 4 batch jobs
├── tests/
│   ├── Delta.*.Tests/                 # One test project per module
│   ├── Delta.Architecture.Tests/      # Governance tests
│   ├── Delta.LoadAndChaos.Tests/      # In-process load/chaos benchmarks
│   ├── load-test.sh                   # curl-based smoke/load driver
│   └── k6/delta-scale.js              # k6 load scenario
├── deploy/
│   ├── docker/Dockerfile.dotnet10     # Multi-stage SDK + chiseled runtime
│   ├── k8s/                           # Deployments, HPA, KEDA scalers
│   ├── observability/                 # OTel Collector, Prometheus, Loki, Grafana
│   └── quartz/README.md               # Quartz PostgreSQL schema guidance
├── docs/                              # Architecture, developer guides, ADRs, implementation plan
├── .agents/                           # AI coding agent rules and skills
├── .github/workflows/ci.yml           # CI pipeline
└── docker-compose.yml
```

---

## 3. Build & Test Without Docker

Every unit, integration, architecture, and chaos test runs offline using SQLite, in-memory
caches, and deterministic stubs.

```bash
dotnet restore Delta.slnx --locked-mode
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
```

What happens:

1. `dotnet restore` reads `Directory.Packages.props` and committed `packages.lock.json`
   files (`--locked-mode` fails if lock files are stale).
2. `dotnet build` compiles all 24 projects with nullable reference types, analyzers, and
   warnings-as-errors in Release.
3. `dotnet test` executes every test project, including architecture governance and
   in-process load/chaos benchmarks.

Run one test project while iterating:

```bash
dotnet test tests/Delta.RiskEngine.Tests/Delta.RiskEngine.Tests.csproj -c Release
```

Run only one test class:

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj \
  -c Release --filter FullyQualifiedName~IngestionServiceTests
```

Format and verify:

```bash
dotnet format Delta.slnx
dotnet format Delta.slnx --verify-no-changes
```

Audit dependencies:

```bash
dotnet list Delta.slnx package --vulnerable --include-transitive
```

---

## 4. Running the Full Stack Locally

### 4.1 Start Infrastructure

```bash
docker compose up -d
```

Services exposed:

| Component | Port(s) |
| :--- | :--- |
| PostgreSQL | 5432 |
| Valkey/Redis | 6379 |
| Kafka | 9092 |
| ScyllaDB | 9042 |
| ClickHouse | 8123, 9000 |
| Loki | 3100 |
| OTel Collector | 4317, 4318, 8889 |
| Prometheus | 9090 |
| Grafana | 3000 |

### 4.2 Start Services

Run each service directly with environment configuration:

```bash
ASPNETCORE_URLS=http://localhost:8080 dotnet run --project services/Delta.EdgeGateway
ASPNETCORE_URLS=http://localhost:8081 dotnet run --project services/Delta.IngestionService
ASPNETCORE_URLS=http://localhost:8082 dotnet run --project services/Delta.RiskEngine
ASPNETCORE_URLS=http://localhost:8083 dotnet run --project services/Delta.LedgerService
ASPNETCORE_URLS=http://localhost:8084 dotnet run --project services/Delta.StreamProcessor
ASPNETCORE_URLS=http://localhost:8085 dotnet run --project services/Delta.QueryService
ASPNETCORE_URLS=http://localhost:8086 dotnet run --project services/Delta.BatchProcessor
```

By default, optional external dependencies are disabled so each service can start
independently:

- `KafkaListenerAutoStartup=false` for the stream processor
- `Delta:ClickHouse:Enabled=false`, `Delta:Scylla:Enabled=false`
- `Delta:Batch:RecurringEnabled=true` uses Quartz in-memory scheduling
- `Delta:Batch:Quartz:PersistentEnabled=false`
- `Delta:Outbox:RelaysEnabled=false` (enable when Kafka is running)

### 4.3 Smoke Test

```bash
curl -sS -X POST http://localhost:8080/api/v1/transactions \
  -H 'Content-Type: application/json' \
  -H 'X-Tenant-Id: tenant-acme' \
  -H 'X-Correlation-Id: corr-1' \
  -H 'Idempotency-Key: idem-1' \
  -d '{"accountId":"acc-1","counterpartyId":"merchant-1","amount":49.99,"currency":"USD","region":"US-EAST","deviceFingerprint":"fp-1"}'
```

Repeating the same request with the same `Idempotency-Key` returns `HTTP 200` with
`idempotentReplay = true`.

### 4.4 Load Driver

```bash
REQUESTS=1000 ./tests/load-test.sh
K6=true REQUESTS=10000 ./tests/load-test.sh
```

---

## 4.5 Container Image Builds and RID Notes

`Directory.Build.props` sets `RestorePackagesWithLockFile=true`, so `dotnet restore --locked-mode`
is the canonical restore for tests and CI. Container builds use `-r linux-x64` because
ReadyToRun publication targets that RID. The shared Dockerfile therefore performs a locked
restore first, then runs a RID-aware `--force-evaluate` restore inside the build layer before
publishing with `--no-restore`. That RID restore also requests `PublishReadyToRun=true`
so the crossgen runtime pack (`Microsoft.NETCore.App.Crossgen2.linux-x64`) is present,
preventing `NETSDK1094` during publish. The repository lock files remain authoritative
for local/CI `--locked-mode` restores and do not encode a production RID.

## 5. Environment Variables Reference

| Variable | Used By | Default |
| :--- | :--- | :--- |
| `ASPNETCORE_URLS` | All services | `http://+:8080` in containers |
| `REDIS_HOST`, `REDIS_PORT` | Ingestion, Gateway | `localhost:6379` (in-memory fallback) |
| `RISK_SERVICE_URL` | Ingestion | `http://localhost:8082` |
| `LEDGER_SERVICE_URL` | Ingestion | `http://localhost:8083` |
| `INGESTION_SERVICE_URL` | Gateway | `http://localhost:8081` |
| `QUERY_SERVICE_URL` | Gateway | `http://localhost:8085` |
| `BATCH_SERVICE_URL` | Gateway | `http://localhost:8086` |
| `KAFKA_BOOTSTRAP_SERVERS` | Stream, Batch | `localhost:9092` |
| `KAFKA_LISTENER_AUTO_STARTUP` | Stream | `false` |
| `POSTGRES_BATCH_URL` | Batch | `Data Source=delta_batch.db` |
| `ConnectionStrings:Batch` | Batch | `Data Source=delta_batch.db` |
| `ConnectionStrings:Ledger` | Ledger | `Data Source=delta_ledger.db` |
| `Delta:Observability:OtlpEnabled` | All | `false` |
| `Delta:Observability:OtlpEndpoint` | All | — |

---

## 6. Working Hours Checklist

- [ ] `dotnet restore --locked-mode` succeeds
- [ ] `dotnet build -c Release` succeeds with zero warnings
- [ ] `dotnet test -c Release` passes (including architecture and load/chaos suites)
- [ ] `dotnet format --verify-no-changes` is clean
- [ ] New business endpoints are controller actions (`[ApiController]`)
- [ ] New configuration has environment-variable and appsettings entries
- [ ] Every externally observable behavior has a test

Continue with [02 — Business Domain & Scenarios](02-business-domain-and-scenarios.md).
