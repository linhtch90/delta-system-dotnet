---
title: "Day-2 Operations: OpenTelemetry, Probes, Kubernetes & Autoscaling"
series: "series-1-architecture-of-real-time-fintech"
part: 5
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["operations"]
prerequisites: ["series-1/part-03"]
code_refs: ["deploy/k8s/delta-deployments-and-hpa.yaml", "deploy/k8s/delta-keda-scalers.yaml", "deploy/docker/Dockerfile.dotnet10", "deploy/observability/otel-collector-config.yaml", "deploy/observability/prometheus.yml", "libs/Delta.Observability/DeltaObservabilityExtensions.cs", ".github/workflows/ci.yml"]
tests: ["tests/Delta.Observability.Tests/ObservabilityTests.cs", "tests/Delta.Architecture.Tests/ArchitectureTests.cs"]
evidence_commands: ["docker compose config -q"]
devto_tags: ["kubernetes", "dotnet", "opentelemetry", "devops"]
---

# Day-2 Operations: OpenTelemetry, Probes, Kubernetes & Autoscaling

> Shipping a service is day one. Day two is keeping it healthy through deploys, node loss,
> dependency outages, and load spikes. This article covers the operational design of Delta
> System: health probes, telemetry export, container builds, Kubernetes topology, and
> autoscaling signals.

## TL;DR

- Expose distinct liveness and readiness endpoints; keep liveness about the process.
- Export OTLP to a collector; Prometheus and Loki sit behind the collector.
- Run non-root chiseled .NET images with ReadyToRun publication for faster startup.
- Spread pods across zones and give termination enough time to drain.
- Use HPA for CPU/memory and KEDA for Kafka lag and batch backlog.
- CI validates builds, tests, formatting, dependency vulnerabilities, and container images.

## Health endpoints

Every service maps:

| Endpoint | Purpose | Typical checks |
| :--- | :--- | :--- |
| `/health/live` | Is the process alive? | Minimal; no external dependencies |
| `/health/ready` | Should this pod receive traffic? | Dependency readiness checks tagged `ready` |
| `/health` | Aggregate health | All registered checks |

Kubernetes deployments use:

```yaml
startupProbe:
  httpGet: { path: /health/live, port: http }
readinessProbe:
  httpGet: { path: /health/ready, port: http }
livenessProbe:
  httpGet: { path: /health/live, port: http }
```

A liveness probe that checks PostgreSQL can cause an outage to cascade into pod restarts.
Readiness is the correct place for dependency checks: failing readiness removes a pod from
service without killing it.

## Graceful shutdown

ASP.NET Core handles SIGTERM with graceful shutdown. Kubernetes gives the pod a termination
grace period (`45–90s` depending on service), and deployments add a small `preStop` sleep so
the endpoint is removed from service before connections close. Controllers pass the request
abort token through services and HTTP clients so in-flight work cancels cleanly.

Batch pods use a longer grace period because partition jobs should be allowed to finish or
checkpoint their current chunk before termination.

## Container image design

`deploy/docker/Dockerfile.dotnet10` is multi-stage:

1. **Build stage:** SDK image, copy repository inputs, restore with lock file, restore with
   `linux-x64` and `PublishReadyToRun=true` to bring in the crossgen pack, publish with
   `--no-restore`.
2. **Runtime stage:** `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`, non-root
   `$APP_UID`, listening on `8080`.

Important details learned from building this image:

- `.editorconfig` must be copied into the build context; otherwise analyzer severities
  differ from local/CI builds (for example CA1848 can become an error inside Docker).
- ReadyToRun publication with `-r linux-x64` needs a RID-aware restore that also requests
  `PublishReadyToRun=true`; otherwise `NETSDK1094` reports a missing runtime package.
- The runtime image contains only the ASP.NET runtime and your published files; no shell or
  package manager, reducing attack surface.

`PublishReadyToRun` trades a larger image for faster cold start, which matters during scale
out.

## Telemetry pipeline

Services export OTLP when `Delta:Observability:OtlpEnabled=true` to:

- collector gRPC `4317` (or HTTP `4318`),
- collector exports metrics as Prometheus on `8889`,
- logs to Loki over OTLP HTTP,
- traces to a configured backend (debug exporter in the local compose stack).

Prometheus scrapes the collector (and optional service scrape targets if `/metrics` is
exposed); Grafana queries Prometheus and Loki. See the observability deep dive for SDK
wiring details.

Operational signals to monitor:

- request rate, error rate, duration by route/service,
- circuit breaker state and retry/timeout rejections,
- outbox backlog count and age,
- Kafka consumer lag and DLQ rate,
- batch execution failures and partition backlog,
- cache hit ratios and invalidation counts,
- JVM-like runtime metrics for .NET: GC, thread pool, exceptions.

## Kubernetes topology

Deployments include:

- `replicas` baseline per service,
- `topologySpreadConstraints` to spread pods across zones,
- resource requests/limits (a request too low causes CPU throttling under load),
- rolling update strategy (`maxUnavailable: 0` for ingestion),
- readiness/liveness/startup probes,
- environment variables for service URLs, Redis, database, Kafka, OTLP endpoint.

The batch deployment runs as Quartz cluster nodes with a persistent PostgreSQL job store;
scheduled cron triggers replace the need for a Kubernetes CronJob. See
`deploy/k8s/delta-keda-scalers.yaml`.

## Autoscaling signals

### HPA for synchronous services

Ingestion uses HorizontalPodAutoscaler on CPU and memory utilization. This is effective for
stateless throughput scaling, provided each pod has bounded concurrency and downstream
dependencies are also protected by bulkheads and rate limits.

### KEDA for event-driven workloads

Stream processor uses KEDA Kafka scaler on consumer group lag:

```yaml
triggers:
  - type: kafka
    metadata:
      bootstrapServers: delta-kafka.delta-prod.svc.cluster.local:9092
      consumerGroup: delta-stream-processor-group
      topic: delta.transactions.validated
      lagThreshold: "5000"
```

Constraint: a Kafka consumer group can use at most one consumer per partition. If the
topic has 12 partitions, scaling to 64 pods leaves 52 idle. Ensure production topic
partition count is at least the maximum replica count.

Batch processor uses KEDA with a PostgreSQL query counting pending/running partitions:

```sql
SELECT count(*) FROM batch_job_partitions WHERE status IN ('PENDING','RUNNING')
```

This scales Quartz nodes based on actual work items rather than CPU alone.

## Deployment and schema upgrades

Two rules prevent deployment incidents:

1. **Backward-compatible schema changes:** expand → deploy → contract. Add nullable
   columns/tables first, deploy application code that tolerates old and new shapes, then
   remove old fields later.
2. **Locked restore and health gating:** CI restores `--locked-mode`, builds with warnings as
   errors, runs tests, and builds images; Kubernetes readiness gates traffic until the new
   pod is healthy.

Quartz schema upgrades are part of the database migration process; keep `ProvisionSchema`
disabled in production.

## Operational failure scenarios

| Scenario | Expected behavior | Detection |
| :--- | :--- | :--- |
| Pod loses dependencies but process alive | Readiness fails; traffic removed | `/health/ready`, dependency metrics |
| Redis outage | Local fallback for rate limits; cache misses | Fallback logs, latency spike |
| Kafka outage | Outbox backlog grows; stream lag stable | Outbox unpublished count/age |
| Batch job failure | Execution/partition marked failed | Batch execution dashboard |
| Node pressure/eviction | Pods reschedule across zones | Topology spread, alerts on restarts |
| Bad deploy | Readiness prevents traffic; rollback image | Error rate and deploy events |

## Security and operational hygiene

- Containers run as non-root on chiseled runtime images.
- Secrets should be injected via your secret manager; compose and Kubernetes manifests use
  development credentials and are templates.
- Limit exposed ports: only the service port and telemetry collector ports from the cluster.
- Keep diagnostics enabled intentionally (`DOTNET_EnableDiagnostics=1` in containers allows
  `dotnet-trace`/`dotnet-dump` attach in staging; disable in hardened production if not
  needed).

## Prove it

```bash
docker compose config -q
dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release
```

Validate manifests with your Kubernetes tooling (`kubectl apply --dry-run=server` or your
GitOps pipeline) before applying to a cluster.

## Design-defense questions

1. Why should `/health/live` not check the database?
2. What happens if `maxReplicaCount` exceeds Kafka topic partitions?
3. Why run a collector instead of exporting directly to each backend?
4. Why is a graceful shutdown delay needed after SIGTERM?
5. What is the risk of low CPU requests combined with HPA CPU targets?
6. Which schema migration patterns are safe under rolling deployments?

## Next reading

- [Series 2, Part 7 — OpenTelemetry for .NET 10](../series-2-production-dotnet10-deep-dives/part-07-opentelemetry-for-dotnet-10.md)
- [Series 3, Part 6 — Capacity Math for .NET Systems](../series-3-reliability-performance-lab/part-06-capacity-math-for-dotnet-systems.md)
- [Architecture deep dive](../../architecture/architecture-deep-dive.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
