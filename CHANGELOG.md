# Changelog

All notable changes to Delta System are recorded here.

## [1.0.0] - 2026-12-18

### Added

- .NET 10 solution scaffold with central package management, lock files, analyzers, warnings
  as errors, and NuGet auditing.
- Shared libraries: domain contracts and async-local request context, observability
  (correlation, RFC 9457 problems, OpenTelemetry, resilience), cache (two-tier near cache,
  idempotency, Redis/in-memory primitives, fixed-window rate limiting), and transactional
  outbox with Kafka producer and relay.
- Seven ASP.NET Core controller services: Edge Gateway, Ingestion, Risk Engine, Ledger,
  Stream Processor, Query, and Batch Processor.
- Quartz.NET 4 batch orchestration with partitioned bulk ingestion, daily settlement
  reconciliation, and outbox housekeeping.
- Architecture governance tests and load/chaos benchmark suites.
- Multi-stage chiseled Dockerfile, docker-compose stack, Kubernetes manifests with HPA and
  KEDA scalers, observability configs, curl/k6 load scripts, and GitHub Actions CI.
- Developer guides, architecture deep dive, ADRs, implementation plan, and agent rules.
