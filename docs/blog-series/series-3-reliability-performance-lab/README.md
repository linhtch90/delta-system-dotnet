# Series 3 — Reliability & Performance Lab

> Measurement and failure engineering for .NET services: honest benchmarking, backpressure,
> chaos experiments, profiling, database performance, and capacity planning.

## Who this is for

- Senior and staff engineers
- SREs and platform engineers
- Performance engineers who need reproducible evidence instead of anecdotes

## Learning outcomes

By the end of this series you will be able to:

- Design load tests that expose tail latency without coordinated omission.
- Prove isolation with rate limits, concurrency limiters, and bulkheads.
- Run deterministic chaos experiments for dependency outages, slow calls, cache failures,
  and poison messages.
- Collect profiling artifacts with .NET diagnostic tools and interpret them.
- Evaluate query plans, keyset pagination, and bulk write patterns.
- Size connection pools, consumers, partitions, and batch workers with capacity math.

## Articles

| Part | Title | Status | Focus |
| :---: | :--- | :---: | :--- |
| 1 | [Benchmarking Honestly: Open-Loop Load, Tail Latency & Coordinated Omission](part-01-benchmarking-honestly.md) | Published | Measurement discipline and evidence |
| 2 | Backpressure and Noisy Neighbors: Rate Limits, Concurrency Limiters & Bulkheads | Planned | Isolation and load shedding |
| 3 | Chaos Engineering in .NET: Dependency Outages, Deadlines, Redis Blackouts & Poison Pills | Planned | Failure injection and degradation |
| 4 | Profiling .NET 10: `dotnet-trace`, `dotnet-counters`, GC & Thread Pool | Planned | Profiling workflow |
| 5 | Database & Batch Performance Physics: Keyset Pagination, Plans & Bulk Writes | Planned | Data performance |
| 6 | Capacity Math for .NET Systems: Little’s Law, USL & Scaling Queues and Workers | Planned | Capacity planning |

## Prerequisites

- [Series 2](../series-2-production-dotnet10-deep-dives/README.md) recommended
- [Performance, load and chaos guide](../../developer-guide/06-performance-load-and-chaos-testing.md)
- [Batch processing guide](../../developer-guide/07-high-performance-batch-processing.md)

## Navigation

- [Editorial roadmap](../00-editorial-roadmap.md)
- [Master study guide](../01-mastery-curriculum-and-study-guide.md)
- [Next series: Engineering Practice & AI-Native Governance](../series-4-engineering-practice-ai-native/README.md)
