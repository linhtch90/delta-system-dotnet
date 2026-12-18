---
title: "Capacity Math for .NET Systems: Little’s Law, USL & Scaling Queues and Workers"
series: "series-3-reliability-performance-lab"
part: 6
level: "staff"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["capacity-planning"]
prerequisites: ["series-3/part-01"]
code_refs: ["services/Delta.BatchProcessor/Services/BatchOptions.cs", "services/Delta.BatchProcessor/Services/BatchJobOrchestrationService.cs", "services/Delta.EdgeGateway/RateLimiting/TenantTokenBucketRateLimiter.cs", "libs/Delta.Observability/DeltaResilienceExtensions.cs", "deploy/k8s/delta-keda-scalers.yaml", "services/Delta.StreamProcessor/Kafka/ValidatedTransactionKafkaConsumer.cs"]
tests: ["tests/Delta.LoadAndChaos.Tests/HighLoadAndChaosTests.cs", "tests/Delta.EdgeGateway.Tests/EdgeGatewayTests.cs"]
evidence_commands: ["dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release"]
devto_tags: ["performance", "architecture", "dotnet", "scaling"]
---

# Capacity Math for .NET Systems: Little’s Law, USL & Scaling Queues and Workers

> Capacity planning is applied queueing theory plus honest measurement. This article gives
> the formulas and concrete sizing checks for the pools, partitions, limits, and workers in
> Delta System, with explicit warning about where measurements are still required.

## TL;DR

- Little’s Law (`L = λ × W`) connects throughput, latency, and concurrency.
- Size database connection pools from average concurrent DB work, not request concurrency.
- Kafka consumer replicas cannot exceed partition count; configure topic partitions for the
  desired max scale.
- Quartz batch clusters scale until partition count is exhausted; tune partition count and
  chunk size together.
- Async .NET does not remove the need to bound concurrency—bulkheads and deadlines do.
- Saturation tails explode well before 100% utilization (Kingman’s formula / USL knee).

## Little’s Law

For a stable system:

\[
L = \lambda \times W
\]

Where:

- \(L\) = average number of items in the system,
- \(\lambda\) = arrival rate (requests/sec),
- \(W\) = average time in system (seconds).

### Sizing a database connection pool

A service receiving \( \lambda = 2,000 \) ledger commits/sec, where the database transaction
takes \( W = 5\text{ ms} = 0.005\text{ s} \), needs on average:

\[
L = 2000 \times 0.005 = 10 \text{ concurrent DB operations}
\]

Add headroom for jitter (for example 50–100%) and enforcement at the pool:

- pool maximum around 15–25 connections per pod,
- upstream concurrency limiter to reject excess work before it queues in the pool.

These numbers are a **worked example**, not a measured Delta benchmark. The input \(W\) must
come from profiling your database and hardware. PostgreSQL generally performs best with a
moderate number of active connections; thousands of idle/sleeping connections add memory and
context-switching overhead.

### Sizing worker concurrency

A stream consumer processing batches where each batch takes \(W = 50\text{ ms}\) and desired
throughput is \( \lambda = 400\text{ batches/sec} \) requires roughly:

\[
L = 400 \times 0.05 = 20 \text{ concurrent batches}
\]

With a default micro-batch size of 100 events, that is 40,000 events/sec across workers—but
only if storage and CPU keep up. Cross-check sink latency and partition count.

## Kafka partitions vs consumer replicas

Kafka assigns each partition to at most one consumer within a consumer group.

`deploy/k8s/delta-keda-scalers.yaml` scales the stream processor up to `maxReplicaCount: 64`
based on lag. Therefore the production topic must have at least 64 partitions. If the topic
has 12 partitions, 52 pods will sit idle.

```text
usable consumers ≤ min(topic partitions, maxReplicaCount)
```

Also account for consumer group rebalances and producer ordering: choosing the key as
`aggregateId` (transaction ID) means events for one transaction stay ordered within a
partition, while different transactions spread across partitions.

## Quartz batch scaling

Bulk ingestion divides work by `partitionCount` (default 8, validated 1–64 in the launch
request). Each partition is one Quartz one-off job:

```text
max useful batch pods ≈ partitionCount (per execution)
```

If you need 32 workers for a large batch, request at least 32 partitions. More partitions
increase scheduling/bookkeeping overhead and smaller per-partition work; tune with
measurement.

Chunk size interacts with throughput:

- small chunks: more commits, more transaction overhead;
- large chunks: longer locks, larger retries, more memory;
- desired: enough rows per chunk to amortize overhead, small enough to recover quickly.

`BatchOptions.StagingMicroBatchSize` (default 2000) amortizes staging inserts, while each
partition job uses the per-request `ChunkSize` (default 1000 in API defaults).

## Rate-limit capacity

The gateway limiter allows `BurstCapacity` per tenant per fixed window (default 5000).

Sizing questions:

- What is the legitimate peak per tenant (requests per second)?
- How much burst tolerance should a tenant have at window edges?
- What headroom protects shared capacity for other tenants?

If 100 tenants each burst 5,000 requests simultaneously, the platform must handle 500,000
requests/window; capacity planning must include a global admission limit or tenant quotas
smaller than the shared capacity. Per-tenant limiting protects fairness; it does not create
capacity.

## Bulkhead permit sizing

`DeltaHttpResilienceOptions.ConcurrencyLimit` (default 500) caps in-flight calls per client.

A useful starting point:

\[
\text{permits} \ge \lambda_{\text{client}} \times W_{\text{client}} \times (1 + \text{headroom})
\]

If the permitted concurrency is too low, healthy traffic gets `429` bulkhead rejections. If
too high, the dependency and caller thread/task resources suffer. Tune using latency and
rejection metrics, then validate with load.

## Timeouts and deadline budgets

A request budget must fit inside the caller’s deadline:

```text
total deadline ≥ attempt timeout × (retries + 1) + backoff + processing overhead
```

Delta’s defaults:

- attempt timeout 750 ms,
- total request timeout 2 s,
- retries disabled for mutations, enabled for idempotent reads.

Risk evaluation has its own deadline (default 50 ms), intentionally shorter than HTTP
timeouts to degrade to manual review quickly. A useful design rule: each layer knows its own
deadline and degrades explicitly rather than waiting for a parent timeout.

## Saturation and tail latency

Queueing theory predicts that latency grows nonlinearly as utilization \( \rho \) approaches
1. A simplified M/M/1 wait approximation:

\[
W_q \propto \frac{\rho}{1-\rho}
\]

At \( \rho = 0.5 \), waiting is moderate; at \( \rho = 0.9 \), it is roughly 9× larger; at
\( \rho = 0.99 \), 99× larger. In real systems, variance and service-time distribution make
tails worse (Kingman’s formula).

Practical implication: keep healthy utilization headroom (commonly 50–70% at peak) and
prefer load shedding (`429`) over unbounded queueing.

The Universal Scalability Law (USL) adds contention and coherency penalties as concurrency
grows; empirical sweeps across concurrency levels reveal a retrograde knee where adding
workers reduces throughput. Measure your workload rather than assuming linear scaling.

## Capacity worksheet

For each service, record:

| Input | Source | Value |
| :--- | :--- | :--- |
| Peak arrival rate \( \lambda \) | Load tests / traffic data | |
| Average service time \( W \) | Profiling / traces | |
| Target utilization \( \rho \) | SLO headroom decision | |
| DB pool size | \( \lambda W (1+h) \) | |
| Bulkhead permits | client-side \( \lambda W (1+h) \) | |
| Worker count | \( \lambda W \) and partitions | |
| Kafka partitions | max consumers × growth headroom | |
| Rate-limit quota | tenant contract + fairness | |

Version the worksheet with the commit/environment that produced the inputs.

## Failure modes from bad sizing

| Sizing mistake | Symptom | Correction |
| :--- | :--- | :--- |
| Huge DB pool | DB contention and memory pressure | Size from `λW`, add bulkhead |
| Kafka replicas > partitions | Idle pods | Increase topic partitions |
| Partition count too low | Batch runs serial | Request appropriate partitions |
| Bulkhead too low | `429` under normal load | Raise permits after measuring |
| No deadline | Requests hang past SLO | Linked cancellation deadlines |
| Targeting 95% utilization | Tail latency explosion | Headroom + load shedding |

## Prove it

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
dotnet test tests/Delta.EdgeGateway.Tests/Delta.EdgeGateway.Tests.csproj -c Release
```

The load/chaos suite tests behavior under controlled concurrency and failure; gateway tests
verify rate-limit quota enforcement. Neither replaces measuring your production database and
broker; supplement with evidence records from staging runs.

## Design-defense questions

1. Why should a database pool be sized from average concurrent DB work rather than incoming
   request concurrency?
2. What happens when Kafka `maxReplicaCount` exceeds partition count?
3. How do chunk size and partition count trade off in batch processing?
4. Why does tail latency explode near full utilization?
5. Why is rate limiting per tenant insufficient to protect total platform capacity?
6. How would you detect the USL saturation knee in a load test?

## Next reading

- [Series 3, Part 1 — Benchmarking Honestly](part-01-benchmarking-honestly.md)
- [Series 3, Part 2 — Backpressure and Noisy Neighbors](part-02-backpressure-and-noisy-neighbors.md)
- [Performance guide](../../developer-guide/06-performance-load-and-chaos-testing.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
