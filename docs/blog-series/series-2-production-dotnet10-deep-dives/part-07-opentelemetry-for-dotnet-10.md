---
title: "OpenTelemetry for .NET 10: Traces, Metrics, Logs & Health Checks"
series: "series-2-production-dotnet10-deep-dives"
part: 7
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["observability-deep-dive"]
prerequisites: ["series-2/part-01"]
code_refs: ["libs/Delta.Observability/DeltaDiagnostics.cs", "libs/Delta.Observability/DeltaObservabilityExtensions.cs", "libs/Delta.Observability/CorrelationMiddleware.cs", "libs/Delta.Observability/DeltaProblemDetailsExceptionHandler.cs", "deploy/observability/otel-collector-config.yaml", "deploy/observability/prometheus.yml", "deploy/observability/loki-config.yaml"]
tests: ["tests/Delta.Observability.Tests/ObservabilityTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release"]
devto_tags: ["dotnet", "opentelemetry", "observability", "aspnetcore"]
---

# OpenTelemetry for .NET 10: Traces, Metrics, Logs & Health Checks

> Observability is a contract between code and operators. This deep dive shows how Delta
> wires OpenTelemetry .NET across tracing, metrics, and logs; how correlation flows into
> telemetry; and how health checks and the collector pipeline fit together.

## TL;DR

- Use built-in .NET instrumentation plus a shared `Delta` `ActivitySource` and `Meter`.
- Enable OTLP export explicitly (`Delta:Observability:OtlpEnabled=true`) so local and tests
  stay quiet by default.
- Enrich logs and spans with `correlationId` and `tenantId` from the request context.
- Expose `/health`, `/health/live`, and `/health/ready` separately from business endpoints.
- Route OTLP through the collector: Prometheus for metrics, Loki for logs, Grafana for
  exploration.

## Three signals, one request

A failing payment should be diagnosable across signals:

| Signal | Question it answers | Delta source |
| :--- | :--- | :--- |
| Trace | Where did time go across services? | ASP.NET Core/HttpClient instrumentation + `Delta` activities |
| Metric | Is the problem systemic or isolated? | Runtime/ASP.NET metrics + `Delta` meter counters |
| Log | What exactly happened in this request? | Structured logs with correlation/tenant scopes |

`DeltaDiagnostics` defines the shared names:

```csharp
public static class DeltaDiagnostics
{
    public const string ActivitySourceName = "Delta";
    public const string MeterName = "Delta";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    public static readonly Meter Meter = new(MeterName);
}
```

All custom activities and metrics are under the `Delta` source/meter, making it easy to add
them to the pipeline once.

## Wiring OpenTelemetry in `AddDeltaObservability`

Each service calls:

```csharp
builder.AddDeltaObservability("delta-ledger-service");
```

The extension registers `AddOpenTelemetry()` with:

- **Tracing:** `AddSource("Delta")`, ASP.NET Core instrumentation, HTTP client instrumentation.
- **Metrics:** meters `Delta` and `Polly`, ASP.NET Core, HTTP client, and runtime
  instrumentation.
- **Logs:** `builder.Logging.AddOpenTelemetry(...)` with scopes and formatted messages when
  enabled.
- **Resource:** service name set to the service identifier.

OTLP export is optional:

```csharp
var otlpEnabled = builder.Configuration.GetValue("Delta:Observability:OtlpEnabled", false);
var otlpEndpoint = builder.Configuration["Delta:Observability:OtlpEndpoint"]
    ?? builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
```

When enabled, exporters use OTLP gRPC to the configured endpoint (the compose collector
listens on `4317`). When disabled, instrumentation still runs locally but does not attempt
network export. Tests therefore do not pollute logs with exporter connection failures.

## Correlation enrichment

[`CorrelationMiddleware`](../../../libs/Delta.Observability/CorrelationMiddleware.cs) does
three observability jobs in one place:

1. Opens a logging scope with `correlationId` and `tenantId` (plus `idempotencyKey` when
   present).
2. Tags the active `Activity` with `delta.correlation_id` and `delta.tenant_id`.
3. Echoes response headers for client-side diagnostics.

Because the scope wraps `await _next(context)`, logs from controllers, services, and error
handlers all inherit the identifiers when the provider includes scopes.

Error handling adds the same context to problem responses. The chain is consistent: a client
report containing a correlation ID can be searched in logs, traces, and error payloads.

## Span design

Default ASP.NET Core instrumentation creates server spans and `HttpClient` instrumentation
creates client spans, so a request crossing gateway → ingestion → risk → ledger produces a
connected trace if W3C `traceparent` propagation is preserved.

Custom activities add domain-level context where useful:

- `outbox.publish` (producer) with `messaging.destination.name`, correlation and tenant tags.
- `stream.micro_batch` with topic and message count.

Keep cardinality in mind: do **not** add unbounded IDs (transaction IDs, raw payloads) as
metric labels. Tags on spans are acceptable for high-cardinality values like transaction IDs;
metric labels should be bounded sets (status, queue, tenant tier—not tenant ID unless bounded
and intended).

## Metrics design

Counters defined in `Delta.Cache.TwoTierNearCache`:

- `delta.cache.hits` (tagged with `layer` = `L1` or `L2`),
- `delta.cache.misses`,
- `delta.cache.invalidations`.

These answer operational questions:

- Is L1 serving most reads or is traffic hitting Redis?
- Did a deployment cause a miss storm?
- Are invalidation rates spiking unexpectedly?

Add metrics when they drive an action (alert, dashboard, capacity decision), not merely
because a counter is easy to create.

## Structured logs

Use structured logging with message templates:

```csharp
_logger.LogInformation(
    "Ledger transaction committed {TransactionId} for account {AccountId} with resulting balance {Balance}",
    transactionId, command.AccountId, newBalance);
```

With scopes enabled, the same entry carries correlation and tenant fields. Two practical
rules:

- Guard expensive log argument evaluation with `IsEnabled` when values require computation.
- Never log secrets, full account numbers, or raw payment payloads. Log identifiers needed
  for triage.

## Health checks

Every service maps three endpoints from `MapDeltaHealthEndpoints`:

| Endpoint | Meaning for orchestrators |
| :--- | :--- |
| `/health/live` | Process is alive and can respond |
| `/health/ready` | Ready to receive traffic (readiness checks) |
| `/health` | Aggregate health |

Kubernetes manifests point liveness/startup probes at `/health/live` and readiness probes at
`/health/ready`. Keeping liveness inexpensive is important: a liveness endpoint that checks
every external dependency can cause cascading restarts during a dependency outage.

Readiness is the place to add dependency checks (database connectivity, required external
services) when a pod should be removed from rotation rather than restarted.

## Collector and backends

The local compose stack runs:

- **OTel Collector:** receives OTLP on gRPC `4317` and HTTP `4318`, exports metrics as
  Prometheus on `8889` and logs to Loki via OTLP HTTP; traces go to the debug exporter by
  default.
- **Prometheus:** scrapes the collector exporter.
- **Loki:** stores structured logs with OTLP resource attributes.
- **Grafana:** queries Prometheus and Loki.

This setup keeps services exporting to one endpoint regardless of backend choice. In
production, configure the collector to export traces to your trace backend (Tempo, Jaeger,
vendor) and set retention, sampling, and batching there.

### Sampling

Default ASP.NET Core/OTel behavior samples all traces unless configured. At high volume,
add head or tail sampling in the collector or SDK. Sampling decisions must preserve error
traces and enough baseline to analyze latency distribution.

## Operational pitfalls

| Pitfall | Consequence | Mitigation |
| :--- | :--- | :--- |
| OTLP export enabled in tests | Slow tests, noisy errors | Default `OtlpEnabled=false` |
| High-cardinality metric labels | Backend overload | Bounded labels only |
| No log scopes | Cannot correlate logs | Register scope middleware |
| Liveness checks external DB | Pods restart during DB outage | Liveness = process; readiness = dependencies |
| Unbounded log payloads | Storage cost and privacy risk | Log IDs and structured fields |
| Missing trace context propagation | Broken traces across hops | W3C propagation + delegating handler |
| Collector not scraping | Silent observability gap | Synthetic checks, collector metrics |

## Prove it

```bash
dotnet test tests/Delta.Observability.Tests/Delta.Observability.Tests.csproj -c Release
```

The tests verify correlation extraction/echo, scope restoration, propagation handler behavior,
problem details metadata, and health endpoint mapping. For live telemetry, run compose with
`Delta__Observability__OtlpEnabled=true` and inspect Prometheus/Grafana.

## Design-defense questions

1. What is the difference between a trace tag and a metric label in terms of cardinality?
2. Why should OTLP export default to disabled?
3. What should `/health/live` check versus `/health/ready`?
4. How does correlation middleware interact with the OpenTelemetry trace context?
5. What would you sample at high volume, and how do you keep error traces?
6. Which metric would tell you a cache deployment is causing a stampede?

## Next reading

- [Series 2, Part 1 — AsyncLocal, DelegatingHandlers & Correlation](part-01-asynclocal-correlation-request-context.md)
- [Series 3, Part 1 — Benchmarking Honestly](../series-3-reliability-performance-lab/part-01-benchmarking-honestly.md)
- [Performance and diagnostics guide](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
