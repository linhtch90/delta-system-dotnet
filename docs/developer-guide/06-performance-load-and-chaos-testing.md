# 06 — Performance, Load & Chaos Testing

Delta System ships both deterministic in-process suites and external load scripts. This
guide explains what each measures and how to run them.

---

## 1. Performance Design Summary

| Mechanism | Location | Effect |
| :--- | :--- | :--- |
| Async I/O and task fan-out | Ingestion, Risk, Stream | High concurrency without blocking threads |
| Linked deadline tokens | Risk, Stream | Fail fast; prevent runaway waits |
| Two-tier near cache + single-flight | Cache library, Query | L1 hits in microseconds; coalesce misses |
| Fixed-window/rate-limit primitives | Cache library, Gateway | O(1) atomic Lua operations |
| Keyset pagination | Batch reader | Constant index seek instead of OFFSET scans |
| Batched writes and partitioned parallelism | Batch jobs | Linear scaling across partitions |
| ReadyToRun publication | Dockerfile | Faster cold startup in containers |
| Source-generated JSON / no reflection hotspots | Domain | Lower serialization overhead |

---

## 2. Deterministic In-Process Suite

`tests/Delta.LoadAndChaos.Tests` verifies:

### High-load latency benchmark

10,000 concurrent transactions (semaphore concurrency 64) through the ingestion use case
with the real parallel risk service, in-process idempotency, and a stub ledger. The test
collects microsecond latencies and asserts an upper bound on P99 while reporting P50/P95/P99
and throughput. Thresholds are generous enough for CI but detect regressions.

### Chaos scenarios

| Scenario | Injection | Expected behavior |
| :--- | :--- | :--- |
| Chaos 1 | Risk client always throws | Calls fail; idempotency lock is released; ledger never called |
| Chaos 2 | Risk rule cache loader hangs 400 ms with 25 ms deadline | Decision is `ManualReviewRequired` with `TIMEOUT_FALLBACK_QUEUE` well before 400 ms |
| Chaos 3 | Rate-limit KV throws | Gateway limiter uses local in-memory fallback |
| Chaos 4 | 5,000 valid stream events + 25 poison pills | 5,000 processed, all poison pills quarantined in DLQ buffer |
| Backpressure | 250 noisy requests vs 100 VIP requests, capacity 100 | Noisy tenant gets 100 allowed / 150 rejected `429`; VIP unaffected |
| Bulk throughput | 50,000 staged rows validated | All mapped with unique IDs within the time budget |

Run:

```bash
dotnet test tests/Delta.LoadAndChaos.Tests/Delta.LoadAndChaos.Tests.csproj -c Release
```

Test output includes the measured latency values.

---

## 3. External Load Testing

### 3.1 curl-based driver

`tests/load-test.sh` sends concurrent `POST /api/v1/transactions` requests to the running
gateway, checking for `202`/`200`:

```bash
GATEWAY_URL=http://localhost:8080 REQUESTS=10000 CONCURRENCY=64 ./tests/load-test.sh
```

It reports request count, failures, elapsed time, and throughput. It fails non-zero if any
request is not accepted/replayed.

### 3.2 k6 scenario

```bash
K6=true REQUESTS=10000 CONCURRENCY=64 ./tests/load-test.sh
```

or directly:

```bash
k6 run -e GATEWAY_URL=http://localhost:8080 -e REQUESTS=10000 -e CONCURRENCY=64 tests/k6/delta-scale.js
```

Thresholds in `delta-scale.js`:
- `http_req_failed < 1%`
- `p95 < 250 ms`
- `p99 < 500 ms`

Custom metrics: `delta_request_duration` and `delta_rejected_requests`.

---

## 4. Profiling and Diagnostics (.NET Tooling)

Where the Java project used JFR/GC labs, Delta uses .NET diagnostics:

```bash
dotnet-counters monitor -p <pid> --counters System.Runtime,Microsoft.AspNetCore.Hosting,Delta
dotnet-trace collect -p <pid> --profile cpu-sampling --duration 00:00:15
dotnet-dump collect -p <pid>
```

- Custom `ActivitySource` and `Meter` are named `Delta` (`DeltaDiagnostics`), with counters
  such as `delta.cache.hits`, `delta.cache.misses`, `delta.cache.invalidations`.
- When OTLP is enabled, traces/metrics/logs are exported to the collector and visible in
  Grafana/Prometheus.

GC/runtime behavior can be inspected with:
- `DOTNET_gcServer=1` for server GC,
- `dotnet-counters` for GC pause and allocation metrics,
- `PublishReadyToRun=true` in the Dockerfile for startup.

---

## 5. Interpreting Results and Setting Budgets

1. Keep P99 latency budgets per endpoint in ADRs or load specs.
2. Investigate regressions with `dotnet-trace` and the OTel traces (correlation IDs link
   gateway → ingestion → risk → ledger).
3. Use the near-cache hit/miss counters to tune TTLs.
4. When adding a downstream call, measure its timeout contribution and confirm the total
   budget still fits.

---

## 6. Known Constraints

- In-process benchmarks exclude network hops and real database/Kafka I/O; they measure
  execution overhead of orchestration and serialization.
- The band-driven external load tests require the stack to be running and configured with
  real or fallback stores.
- SQLite tests are not performance-equivalent to PostgreSQL; use PostgreSQL for production
  sizing.

Continue with [07 — High-Performance Batch Processing](07-high-performance-batch-processing.md).
