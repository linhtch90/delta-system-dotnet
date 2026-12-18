# Series 0 — Building a Production .NET 10 Service

> A hands-on path from a single payment scenario to a production-shaped .NET 10 service:
> controllers, validation, typed clients, EF Core transactions, Redis idempotency, Kafka
> workers, Quartz jobs, and an offline testing workflow.

## Who this is for

- .NET developers new to distributed services
- Backend engineers moving from monoliths or CRUD APIs to event-driven systems
- Readers who want concrete building blocks before studying the architecture series

## Learning outcomes

By the end of this series you will be able to:

- Explain where to draw service boundaries around a real business capability.
- Build controller-based ASP.NET Core endpoints with predictable JSON and RFC 9457 errors.
- Call downstream services with deadlines, correlation propagation, and mutation-safe
  resilience.
- Persist state with EF Core transactions and stage outbox events atomically.
- Implement idempotency and caching with Redis primitives and safe fallbacks.
- Consume Kafka safely and schedule work with Quartz.NET.
- Test and run services locally without requiring Docker for the default test suite.

## Articles

| Part | Title | Status | Focus |
| :---: | :--- | :---: | :--- |
| 1 | [From Monolith to Services: Tracing One $50 Payment End to End](part-01-from-monolith-to-services.md) | Published | Boundaries and the end-to-end payment path |
| 2 | [Your First Production-Grade .NET 10 API: Classic Controllers, Records & Problem Details](part-02-first-production-grade-api.md) | Published | Controllers, validation, JSON, error responses |
| 3 | [Calling Downstream Services Safely: Typed HttpClients, Deadlines & Correlation](part-03-calling-downstream-services-safely.md) | Published | Typed clients and context propagation |
| 4 | [Persistence Without Surprises: EF Core Transactions & the Transactional Outbox](part-04-persistence-and-outbox.md) | Published | Atomic ledger + outbox |
| 5 | [Redis for Payments: Idempotency, Caching & Atomic Lua Without Race Conditions](part-05-redis-for-payments.md) | Published | Idempotency, cache, Lua, fallbacks |
| 6 | [Events in Motion: Kafka Consumers, Background Workers & Quartz.NET Jobs](part-06-kafka-workers-and-quartz-jobs.md) | Published | Stream consumer and scheduled jobs |
| 7 | [Run and Test the Whole Stack Locally Without Docker](part-07-run-and-test-locally.md) | Published | Offline tests and local stack |

## Prerequisites

- Basic C# and ASP.NET Core familiarity
- [Developer onboarding guide](../../developer-guide/01-onboarding-and-quickstart.md)

## Navigation

- [Editorial roadmap](../00-editorial-roadmap.md)
- [Master study guide](../01-mastery-curriculum-and-study-guide.md)
- [Next series: Architecture of a Real-Time Fintech Platform](../series-1-architecture-of-real-time-fintech/README.md)
