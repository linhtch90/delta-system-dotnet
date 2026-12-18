# Series 1 — Architecture of a Real-Time Fintech Platform

> System design decisions behind Delta System: service boundaries, the fast transaction
> path, eventual consistency, polyglot persistence, batch processing, and day-2 operations.

## Who this is for

- Mid-level and senior backend engineers
- Architects preparing for system-design interviews
- Readers who want to understand trade-offs before reading line-by-line implementation

## Learning outcomes

By the end of this series you will be able to:

- Defend service boundaries based on business capabilities and consistency requirements.
- Explain CQRS read isolation and when each data store fits the job.
- Describe how idempotency, risk checks, and ledger commits combine without distributed
  transactions.
- Design an at-least-once event pipeline with idempotent consumers and dead-letter handling.
- Plan batch throughput with partitioning, keyset pagination, and checkpoints.
- Define operational signals, health probes, and scaling policies for each service.

## Articles

| Part | Title | Status | Focus |
| :---: | :--- | :---: | :--- |
| 1 | [Service Boundaries That Hold: CQRS, Data Ownership & Polyglot Persistence](part-01-service-boundaries-that-hold.md) | Published | Boundaries, data ownership, store selection |
| 2 | [The Fast Path: Risk Before Mutation, Idempotent Checkout & ACID Ledger](part-02-the-fast-path.md) | Published | Transaction invariants in one path |
| 3 | [Eventual Consistency by Design: Outbox → Kafka → ClickHouse & ScyllaDB](part-03-eventual-consistency-by-design.md) | Published | Streaming and analytical read model |
| 4 | [Batch at Scale with Quartz.NET 4: Partitioned Ingestion, Settlement & Housekeeping](part-04-batch-at-scale-with-quartz.md) | Published | Batch architecture |
| 5 | [Day-2 Operations: OpenTelemetry, Probes, Kubernetes & Autoscaling](part-05-day-2-operations.md) | Published | Operating the platform |

## Prerequisites

- [Series 0](../series-0-building-production-dotnet10-service/README.md) or equivalent
  ASP.NET Core experience
- [System design guide](../../developer-guide/05-system-design-architecture-and-adrs.md)
- [Architecture deep dive](../../architecture/architecture-deep-dive.md)

## Navigation

- [Editorial roadmap](../00-editorial-roadmap.md)
- [Master study guide](../01-mastery-curriculum-and-study-guide.md)
- [Next series: Production .NET 10 Deep Dives](../series-2-production-dotnet10-deep-dives/README.md)
