# Delta System — Implementation Plan

This plan describes the phased delivery of Delta System and the verification checklist used
to confirm completion.

## Phase 0 — Discovery & Decisions

- Survey service boundaries, ports, HTTP contracts, SQL, concurrency, and caching patterns.
- Decide on .NET 10 stack and idiomatic mappings (ADR-0001).
- Decide on Quartz.NET 4 for batch orchestration (ADR-0002).
- Decide on commit strategy: Conventional Commits, atomic green commits, linear history.

**Status:** Complete.

## Phase 1 — Bootstrap & Engineering Standards

- Pin SDK in `global.json`.
- Add `.editorconfig`, `NuGet.config`, `.gitignore`, MIT `LICENSE`.
- Configure `Directory.Build.props` (nullable, analyzers, warnings-as-errors, deterministic
  build, NuGet audit, lock files, central package management).
- Declare package versions in `Directory.Packages.props`.
- Create `Delta.slnx`, 4 libraries, 7 services, 13 test projects with lock files.

**Status:** Complete.

## Phase 2 — Shared Platform Libraries

### Delta.Common.Domain
- Immutable records for transactions, risk, ledger, analytics, and batch.
- `RequestContext` and `AsyncLocal` holder.
- Domain exceptions.
- JSON options with source-generated metadata and risk decision converter.
- Unit tests.

### Delta.Observability
- Correlation middleware and propagation handler.
- Problem details exception handler and validation factory.
- OTel tracing/metrics/logging wiring.
- Resilience defaults and health endpoints.
- Unit tests.

### Delta.Cache
- Distributed KV abstractions (Redis Lua + in-memory).
- Idempotency services.
- Two-tier near cache with single-flight and invalidation.
- Fixed-window rate limiter primitive.
- Unit tests.

### Delta.Outbox
- Outbox entity and EF configuration.
- Mandatory-transaction publisher.
- Relay worker/coordinator with `SKIP LOCKED` PostgreSQL path.
- Kafka producer and sink with acks-all/idempotence.
- Unit tests with SQLite.

**Status:** Complete.

## Phase 3 — Fast-Path Services

| Service | Deliverables | Status |
| :--- | :--- | :---: |
| Risk Engine | Parallel evaluation, deadline fallback, controller, tests | Complete |
| Ledger | EF Core entities/context, ACID command service, outbox staging, controller, tests | Complete |
| Ingestion | Idempotency flow, typed clients, decision mapping, controller, tests | Complete |
| Edge Gateway | Tenant rate limiter with fallback, typed clients, routes, tests | Complete |

## Phase 4 — Streaming, Query, Batch

| Service | Deliverables | Status |
| :--- | :--- | :---: |
| Stream Processor | Micro-batching, DLQ isolation, ClickHouse/Scylla sinks, fallbacks, optional Kafka consumer, tests | Complete |
| Query | Near-cached summary, ClickHouse adapter, Scylla adapter, projection fallback, controller, tests | Complete |
| Batch Processor | Quartz.NET 4 orchestration, staging, partitions, checkpoints, dead letters, settlement, housekeeping, API, tests | Complete |

## Phase 5 — Verification Suites

- Architecture governance tests.
- High-load latency benchmark.
- Chaos fault injection, backpressure, stream flood, and bulk validation benchmarks.
- External curl driver and k6 script.

**Status:** Complete.

## Phase 6 — Deployment & CI

- `.NET 10` multi-stage Dockerfile.
- `docker-compose.yml` with the full Delta infrastructure stack.
- Kubernetes manifests (deployments, HPA, KEDA) without CronJob.
- Observability configs.
- Quartz schema provisioning notes.
- GitHub Actions workflow.

**Status:** Complete.

## Phase 7 — Documentation & Repository Governance

- README, developer guides 01–07, architecture deep dive, PlantUML sources.
- ADRs, implementation plan.
- AGENTS.md, CLAUDE.md, CONTRIBUTING, SECURITY, CHANGELOG, THIRD-PARTY-NOTICES.
- `.agents` rules/skills and Copilot instructions.

**Status:** Complete.

## Phase 8 — Final Verification

- `dotnet restore --locked-mode`
- `dotnet format --verify-no-changes`
- `dotnet build -c Release`
- `dotnet list package --vulnerable --include-transitive`
- `dotnet test -c Release` (all projects)
- `docker compose config`
- Local end-to-end smoke script (documented)

**Status:** Complete.

## Phase 9 — Blog Series & Editorial System

- Editorial roadmap, master study guide, glossary, style guide, article and series templates.
- Evidence protocol and benchmark record template.
- Blog validation script (`scripts/validate_blog.py`) and CI validation job.
- Launch set articles:
  - Series 0 Part 1 — From Monolith to Services
  - Series 1 Part 1 — Service Boundaries That Hold
  - Series 2 Part 1 — AsyncLocal, DelegatingHandlers & Correlation
  - Series 3 Part 1 — Benchmarking Honestly
- Series index pages for all five series.
- Remaining 24 planned articles scheduled for the 14-week cadence in the roadmap.

**Status:** Phase 0 and launch set complete; publication cadence planned.

## Verification Checklist

| Area | Implementation | Status |
| :--- | :--- | :---: |
| Service count and names | 7 services | Done |
| Ports | 8080–8086 (container 8080 mapped) | Done |
| HTTP paths/JSON/status | Defined and tested | Done |
| Idempotency semantics | Acquire/lookup/complete/release | Done |
| Risk scoring thresholds | Documented and tested | Done |
| Ledger + outbox transaction | Same transaction | Done |
| Outbox relay | `SKIP LOCKED`, acks-all | Done |
| Stream sinks | ClickHouse, Scylla, Redis invalidation | Done |
| Query adapters | ClickHouse, Scylla, near cache | Done |
| Batch jobs | 3 Quartz-orchestrated jobs | Done (ADR-0002) |
| Scheduling | Quartz UTC cron triggers | Done |
| Diagnostics | .NET diagnostics documented + in-process suites | Documented |
| Docs & agent rules | Present | Done |
| Blog editorial system and launch set | 4 published, 24 planned | Done |
