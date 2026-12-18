# Series 2 — Production .NET 10 Deep Dives

> Implementation-level articles on the .NET 10 mechanics that make the architecture work:
> async context, resilience pipelines, EF Core boundaries, outbox relay, cache coherence,
> stream processing, and OpenTelemetry.

## Who this is for

- Senior .NET engineers
- Readers implementing similar primitives in their own services
- Engineers responsible for code review and reliability standards

## Learning outcomes

By the end of this series you will be able to:

- Propagate request context across async work and HTTP calls without leaking state.
- Configure Polly v8 based resilience pipelines with mutation-safe retry policy.
- Model EF Core concurrency tokens, explicit transactions, and targeted raw SQL.
- Implement a transactional outbox and relay with correct at-least-once semantics.
- Build a two-tier near cache with single-flight loading and invalidation.
- Process Kafka streams with micro-batches, deadlines, and poison-pill isolation.
- Instrument services with traces, metrics, logs, and health checks.

## Articles

| Part | Title | Status | Focus |
| :---: | :--- | :---: | :--- |
| 1 | [AsyncLocal, DelegatingHandlers & Correlation: Request Context Done Right](part-01-asynclocal-correlation-request-context.md) | Published | Request context and propagation |
| 2 | [Resilience in .NET with Polly v8: Timeouts, Circuit Breakers & Bulkheads](part-02-resilience-with-polly-v8.md) | Published | Typed client resilience |
| 3 | [EF Core 10 in Production: Concurrency Tokens, Explicit Transactions & Raw SQL](part-03-ef-core-10-in-production.md) | Published | Persistence boundaries |
| 4 | [The Transactional Outbox in .NET: SKIP LOCKED, At-Least-Once & Idempotent Consumers](part-04-transactional-outbox-in-dotnet.md) | Published | Outbox relay |
| 5 | [Two-Tier Near Cache Internals: Single-Flight, Pub/Sub Invalidation & Redis Lua](part-05-two-tier-near-cache-internals.md) | Published | Cache coherence |
| 6 | [Stream Processing in .NET: Channels, Micro-Batches & Parallel Sink Fan-Out](part-06-stream-processing-in-dotnet.md) | Published | Stream processor |
| 7 | [OpenTelemetry for .NET 10: Traces, Metrics, Logs & Health Checks](part-07-opentelemetry-for-dotnet-10.md) | Published | Observability |

## Prerequisites

- [Series 0](../series-0-building-production-dotnet10-service/README.md)
- [Series 1](../series-1-architecture-of-real-time-fintech/README.md) recommended
- [Codebase tour](../../developer-guide/03-dotnet10-codebase-tour.md)

## Navigation

- [Editorial roadmap](../00-editorial-roadmap.md)
- [Master study guide](../01-mastery-curriculum-and-study-guide.md)
- [Next series: Reliability & Performance Lab](../series-3-reliability-performance-lab/README.md)
