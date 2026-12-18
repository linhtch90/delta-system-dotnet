---
title: "Profiling .NET 10: dotnet-trace, dotnet-counters, GC & Thread Pool"
series: "series-3-reliability-performance-lab"
part: 4
level: "staff"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["profiling"]
prerequisites: ["series-3/part-01"]
code_refs: ["libs/Delta.Observability/DeltaDiagnostics.cs", "libs/Delta.Observability/DeltaObservabilityExtensions.cs", "tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "deploy/docker/Dockerfile.dotnet10"]
tests: ["tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "tests/Delta.Observability.Tests/ObservabilityTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["dotnet", "performance", "profiling", "diagnostics"]
---

# Profiling .NET 10: dotnet-trace, dotnet-counters, GC & Thread Pool

> A benchmark tells you latency worsened; profiling tells you why. This article covers the
> .NET diagnostic tools and workflow used to investigate CPU, allocations, GC, thread-pool
> starvation, lock contention, and dependency wait time in Delta System.

## TL;DR

- Start with metrics (`dotnet-counters`, OpenTelemetry) to locate the problem class.
- Use CPU sampling (`dotnet-trace`) to find hot stacks and lock contention.
- Use allocation/GC traces to diagnose excessive allocations and Gen2 pauses.
- Check thread-pool starvation before blaming databases or dependencies.
- Profile Release builds with a realistic load and record the evidence environment.
- Keep custom `ActivitySource`/`Meter` signals to correlate runtime behavior with requests.

## Toolbox overview

| Tool | Question it answers | Artifact |
| :--- | :--- | :--- |
| `dotnet-counters` | Is CPU, GC, allocation, thread pool, exception rate abnormal? | Live console/CSV |
| `dotnet-trace` | Which call stacks burn CPU? Where are locks/waits? | `.nettrace` |
| `dotnet-dump` | What is in memory during a hang/leak? | `.dmp` |
| OpenTelemetry metrics | Service-level latency/error patterns | OTLP / Prometheus |
| OpenTelemetry traces | Which span/hop spends time? | Trace backend |
| k6/load harness | Is the workload representative? | scenario + evidence |

## Step 1: establish a baseline with counters

Run a service under a controlled workload and watch counters:

```bash
dotnet-counters monitor -p <pid> --counters \
  System.Runtime,Microsoft.AspNetCore.Hosting,Delta
```

Key runtime counters:

| Counter | What to watch for |
| :--- | :--- |
| CPU usage | Plateau near limit or spiky loops |
| GC heap size / gen2 count | Unbounded growth or frequent Gen2 collections |
| Allocation rate | High rate causing GC pressure |
| Thread pool queue length | Starvation or blocking work |
| Thread pool completed work item count | Work throughput vs queue growth |
| Exception count | High exception rate costing CPU |
| Requests/sec & request duration | Correlation with host metrics |

Custom `Delta` meter emits cache counters (`delta.cache.hits/misses/invalidations`), and the
resilience pipeline emits Polly metrics when OpenTelemetry metrics are enabled.

## Step 2: capture a CPU trace

```bash
dotnet-trace collect -p <pid> --profile cpu-sampling --duration 00:00:20 -o /tmp/delta-cpu.nettrace
```

Analyze in Visual Studio, PerfView, or `dotnet-trace report` if supported by your tooling.
Look for:

- hot application methods (serialization, regex, logging, allocation loops),
- synchronization/lock contention (Monitor, SemaphoreSlim, lock in hot paths),
- blocking calls on async paths (`.Result`, `.Wait()`, sync-over-async),
- thread-pool starvation: long queues with idle CPU suggest blocking work items.

Fast-path services are I/O-bound with async calls; CPU should mostly be JSON, DI/controller
overhead, and metrics/logging. A hot CPU stack in a dependency wait usually means synchronous
blocking or a busy loop.

## Step 3: inspect allocations and GC

Capture a GC/allocations profile (tooling profile name varies by SDK; use `--profile gc-verbose`
or the runtime providers in `dotnet-trace`):

```bash
dotnet-trace collect -p <pid> --profile gc-verbose --duration 00:00:20 -o /tmp/delta-gc.nettrace
```

What to look for:

- high allocations in request hot paths (avoidable LINQ/lambdas on every request, large
  string concatenation, repeated `JsonSerializerOptions` creation),
- large object heap allocations (big buffers/serialized payloads),
- Gen2 collection frequency and pause impact,
- `LOH` growth that suggests unbounded buffering.

In Delta, watch the stream processor and batch processor for buffered payload lists; the
maximum size should be bounded by configuration.

## Step 4: thread pool and async correctness

.NET services do not need one thread per request, but they are still sensitive to blocking
work:

- All I/O should be async and accept `CancellationToken`.
- Never call `.Result`/`.Wait()` on async work inside request paths.
- CPU-bound fan-out should use bounded parallelism rather than `Task.Run` loops with no
  limit.
- `Task.WhenAll` fan-out should have a deadline token (as in risk and stream processing).

If CPU is low, thread-pool queue length is high, and request latency grows, suspect blocking
synchronously on async calls or thread-pool starvation from uncontrolled parallel work.

## Step 5: memory analysis with `dotnet-dump`

For suspected leaks (growing process RSS across hours):

```bash
dotnet-dump collect -p <pid> -o /tmp/delta.dmp
dotnet-dump analyze /tmp/delta.dmp
# then commands inside analyze: clrheap -stat, dumpheap -stat, gcroot <obj>
```

Ask questions before collecting: which object type grows, and what roots keep it alive?
Common culprits are unbounded static caches, event handlers/subscriptions not disposed,
captured contexts in long-lived tasks, and unbounded queues/DLQ buffers.

## Profiling in containers

Containers need diagnostic support enabled:

```dockerfile
ENV DOTNET_EnableDiagnostics=1
```

Then attach from the host or a sidecar with matching tooling. Ensure the troubleshooting
container has access to the target process namespace and `SYS_PTRACE` as required by your
cluster policy. In hardened production, disable diagnostics or restrict access.

## Starting the process for profiling

Avoid Debug builds for performance analysis. Build Release and run with a fixed
configuration:

```bash
dotnet run -c Release --project services/Delta.RiskEngine
```

For container reproducibility, use the published image and record the image digest in the
evidence record. Also record CPU limits, GC mode, and environment variables—server GC vs
workstation GC changes results significantly.

## Evidence protocol

Every profiling claim that appears in an article must include:

- commit SHA, .NET SDK/runtime version, OS/kernel, CPU, memory,
- build configuration (Release, container image digest),
- workload command and duration,
- counter snapshot or trace summary,
- what was observed and what was ruled out.

Use `_templates/evidence-record.md` and store the record under `docs/blog-series/evidence/`.
Keep raw traces out of the repository if large; store summaries and hashes/links.

## Failure analysis checklist

| Symptom | First check | Then inspect |
| :--- | :--- | :--- |
| High latency, low CPU | Thread-pool queue, blocking calls | CPU trace stacks |
| High CPU under load | Request profile, serialization/allocation | CPU trace, allocation trace |
| Latency spikes periodically | Gen2 GC / LOH | GC trace, allocation sites |
| Memory grows over time | Heap stat, queue sizes | `dotnet-dump` roots |
| Many exceptions logged | Exception count | Stack traces, retry storms |
| Cache-heavy workload slow | Hit ratio, single-flight | Cache counters + trace spans |

## Prove it

Run the load suite to generate a representative workload in-process:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

For live profiling, start a service and run the load driver (see Series 3 Part 1):

```bash
REQUESTS=5000 CONCURRENCY=64 ./tests/load-test.sh
```

## Design-defense questions

1. When would you reach for `dotnet-counters` versus `dotnet-trace`?
2. What pattern in a CPU trace suggests sync-over-async?
3. Why can a server be CPU-underutilized yet latency-saturated?
4. Which counters distinguish GC pressure from thread-pool starvation?
5. Why should profiling run against Release builds with realistic load?
6. What makes an evidence record reproducible for another engineer?

## Next reading

- [Series 3, Part 1 — Benchmarking Honestly](part-01-benchmarking-honestly.md)
- [Series 2, Part 7 — OpenTelemetry for .NET 10](../series-2-production-dotnet10-deep-dives/part-07-opentelemetry-for-dotnet-10.md)
- [Performance guide](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
