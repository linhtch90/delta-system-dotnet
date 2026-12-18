# Delta System — Blog Series Editorial Roadmap

This directory is the source of truth for Delta System’s technical writing. The blog teaches
production engineering on .NET 10 distributed systems using Delta as a working reference
architecture: **28 articles across five series**, plus a study guide and editorial standards.

The repository documentation remains operational reference material:

- `docs/developer-guide/` — how to work on and extend the repository.
- `docs/architecture/` — architecture narrative and diagrams.
- `docs/adr/` — decision records.
- `docs/blog-series/` — teaching articles, labs, and learner paths.

---

## 1. Editorial principles

1. **Explain once, link everywhere.** Each concept has one canonical deep dive; other
   articles recap only what is needed and link to it.
2. **Problem first, implementation second.** Every article begins with a failure mode or
   design pressure before showing code.
3. **Evidence over adjectives.** Performance and chaos claims require reproducible evidence
   records; volatile metrics never appear in titles.
4. **Standalone voice.** Articles describe Delta System directly; no external origin stories.
5. **Small, verifiable code paths.** Link to real repository files and tests; do not paste
   entire classes.
6. **Operate in production terms.** Include trade-offs, failure behavior, limits, and a
   “Prove it” section with runnable commands.

---

## 2. Series map

| Series | Directory | Posts | Audience |
| :--- | :--- | :---: | :--- |
| **Series 0** | [Building a Production .NET 10 Service](series-0-building-production-dotnet10-service/README.md) | 7 | Beginner → mid-level .NET developers |
| **Series 1** | [Architecture of a Real-Time Fintech Platform](series-1-architecture-of-real-time-fintech/README.md) | 5 | Mid-level → senior backend engineers, architects |
| **Series 2** | [Production .NET 10 Deep Dives](series-2-production-dotnet10-deep-dives/README.md) | 7 | Senior .NET engineers |
| **Series 3** | [Reliability & Performance Lab](series-3-reliability-performance-lab/README.md) | 6 | Senior → staff engineers, SREs, performance engineers |
| **Series 4** | [Engineering Practice & AI-Native Governance](series-4-engineering-practice-ai-native/README.md) | 3 | Tech leads, staff engineers |
| **Core** | [Master Study Guide](01-mastery-curriculum-and-study-guide.md) | — | All readers |

Supporting documents:

- [Style Guide](style-guide.md)
- [Glossary](glossary.md)
- [Evidence Directory](evidence/README.md)
- [Article Template](_templates/article.md)
- [Series Index Template](_templates/series-index.md)

---

## 3. Complete catalog

### Series 0 — Building a Production .NET 10 Service (7 articles)

| ID | Title | Status | Focus | Canonical for |
| :---: | :--- | :---: | :--- | :--- |
| A1 | [From Monolith to Services: Tracing One $50 Payment End to End](series-0-building-production-dotnet10-service/part-01-from-monolith-to-services.md) | Published | Boundaries, synchronous fast path, asynchronous analytics path | System overview |
| A2 | [Your First Production-Grade .NET 10 API: Classic Controllers, Records & Problem Details](series-0-building-production-dotnet10-service/part-02-first-production-grade-api.md) | Published | Controller-only endpoints, validation, JSON contracts, RFC 9457 errors | API surface conventions |
| A3 | [Calling Downstream Services Safely: Typed HttpClients, Deadlines & Correlation](series-0-building-production-dotnet10-service/part-03-calling-downstream-services-safely.md) | Published | Typed clients, mutation-safe resilience, header propagation | Client composition |
| A4 | [Persistence Without Surprises: EF Core Transactions & the Transactional Outbox](series-0-building-production-dotnet10-service/part-04-persistence-and-outbox.md) | Published | One transaction for ledger mutation + outbox event | Transaction basics |
| A5 | [Redis for Payments: Idempotency, Caching & Atomic Lua Without Race Conditions](series-0-building-production-dotnet10-service/part-05-redis-for-payments.md) | Published | Lock ownership, replay cache, local fallbacks | Redis basics |
| A6 | [Events in Motion: Kafka Consumers, Background Workers & Quartz.NET Jobs](series-0-building-production-dotnet10-service/part-06-kafka-workers-and-quartz-jobs.md) | Published | Manual commits, DLQ isolation, scheduled vs on-demand jobs | Worker basics |
| A7 | [Run and Test the Whole Stack Locally Without Docker](series-0-building-production-dotnet10-service/part-07-run-and-test-locally.md) | Published | Offline SQLite/stub tests + optional compose stack | Local development |

### Series 1 — Architecture of a Real-Time Fintech Platform (5 articles)

| ID | Title | Status | Focus | Canonical for |
| :---: | :--- | :---: | :--- | :--- |
| B1 | [Service Boundaries That Hold: CQRS, Data Ownership & Polyglot Persistence](series-1-architecture-of-real-time-fintech/part-01-service-boundaries-that-hold.md) | Published | Why seven services, read/write ownership, store fit | Architecture boundaries |
| B2 | [The Fast Path: Risk Before Mutation, Idempotent Checkout & ACID Ledger](series-1-architecture-of-real-time-fintech/part-02-the-fast-path.md) | Published | Four invariants traced through one transaction | Fast-path design |
| B3 | [Eventual Consistency by Design: Outbox → Kafka → ClickHouse & ScyllaDB](series-1-architecture-of-real-time-fintech/part-03-eventual-consistency-by-design.md) | Published | At-least-once flow, consumer idempotency, sink selection | Event-driven architecture |
| B4 | [Batch at Scale with Quartz.NET 4: Partitioned Ingestion, Settlement & Housekeeping](series-1-architecture-of-real-time-fintech/part-04-batch-at-scale-with-quartz.md) | Published | Clustered scheduling, deterministic partitions, checkpoints | Batch architecture |
| B5 | [Day-2 Operations: OpenTelemetry, Probes, Kubernetes & Autoscaling](series-1-architecture-of-real-time-fintech/part-05-day-2-operations.md) | Published | Health, signals, HPA/KEDA, graceful lifecycle | Operations |

### Series 2 — Production .NET 10 Deep Dives (7 articles)

| ID | Title | Status | Focus | Canonical for |
| :---: | :--- | :---: | :--- | :--- |
| C1 | [AsyncLocal, DelegatingHandlers & Correlation: Request Context Done Right](series-2-production-dotnet10-deep-dives/part-01-asynclocal-correlation-request-context.md) | Published | Immutable context, scopes, propagation, async pitfalls | Request context & correlation |
| C2 | [Resilience in .NET with Polly v8: Timeouts, Circuit Breakers & Bulkheads](series-2-production-dotnet10-deep-dives/part-02-resilience-with-polly-v8.md) | Published | Standard resilience pipeline; no retries on mutations | Resilience |
| C3 | [EF Core 10 in Production: Concurrency Tokens, Explicit Transactions & Raw SQL](series-2-production-dotnet10-deep-dives/part-03-ef-core-10-in-production.md) | Published | Optimistic locking, SQL boundaries, upserts | Persistence deep dive |
| C4 | [The Transactional Outbox in .NET: SKIP LOCKED, At-Least-Once & Idempotent Consumers](series-2-production-dotnet10-deep-dives/part-04-transactional-outbox-in-dotnet.md) | Published | Mandatory transaction, relay claiming, Kafka acks | Outbox deep dive |
| C5 | [Two-Tier Near Cache Internals: Single-Flight, Pub/Sub Invalidation & Redis Lua](series-2-production-dotnet10-deep-dives/part-05-two-tier-near-cache-internals.md) | Published | L1/L2 coherence, stampede collapse, atomic scripts | Cache & Redis deep dive |
| C6 | [Stream Processing in .NET: Channels, Micro-Batches & Parallel Sink Fan-Out](series-2-production-dotnet10-deep-dives/part-06-stream-processing-in-dotnet.md) | Published | `Chunk`, deadlines, `Task.WhenAll`, poison pills | Streaming deep dive |
| C7 | [OpenTelemetry for .NET 10: Traces, Metrics, Logs & Health Checks](series-2-production-dotnet10-deep-dives/part-07-opentelemetry-for-dotnet-10.md) | Published | `ActivitySource`, `Meter`, OTLP wiring, tags | Observability deep dive |

### Series 3 — Reliability & Performance Lab (6 articles)

| ID | Title | Status | Focus | Canonical for |
| :---: | :--- | :---: | :--- | :--- |
| D1 | [Benchmarking Honestly: Open-Loop Load, Tail Latency & Coordinated Omission](series-3-reliability-performance-lab/part-01-benchmarking-honestly.md) | Published | Measurement discipline and evidence format | Benchmark methodology |
| D2 | [Backpressure and Noisy Neighbors: Rate Limits, Concurrency Limiters & Bulkheads](series-3-reliability-performance-lab/part-02-backpressure-and-noisy-neighbors.md) | Published | Tenant isolation, fallback, 429 semantics | Backpressure |
| D3 | [Chaos Engineering in .NET: Dependency Outages, Deadlines, Redis Blackouts & Poison Pills](series-3-reliability-performance-lab/part-03-chaos-engineering-in-dotnet.md) | Published | Failure injection and guaranteed degradation | Chaos engineering |
| D4 | [Profiling .NET 10: `dotnet-trace`, `dotnet-counters`, GC & Thread Pool](series-3-reliability-performance-lab/part-04-profiling-dotnet-10.md) | Published | Evidence-driven profiling workflow | Profiling |
| D5 | [Database & Batch Performance Physics: Keyset Pagination, Plans & Bulk Writes](series-3-reliability-performance-lab/part-05-database-and-batch-performance-physics.md) | Published | Defensive SQL and batch throughput | Data performance |
| D6 | [Capacity Math for .NET Systems: Little’s Law, USL & Scaling Queues and Workers](series-3-reliability-performance-lab/part-06-capacity-math-for-dotnet-systems.md) | Published | Sizing pools, consumers, Quartz nodes, partitions | Capacity planning |

### Series 4 — Engineering Practice & AI-Native Governance (3 articles)

| ID | Title | Status | Focus | Canonical for |
| :---: | :--- | :---: | :--- | :--- |
| E1 | [The Zero-Docker Test Pyramid for Distributed .NET Systems](series-4-engineering-practice-ai-native/part-01-zero-docker-test-pyramid.md) | Published | Offline-first testing and architecture tests | Testing strategy |
| E2 | [Build Guardrails and Supply Chain: Analyzers, Lock Files, Chiseled Images & CI](series-4-engineering-practice-ai-native/part-02-build-guardrails-and-supply-chain.md) | Published | Warning policy, lock files, RID-aware ReadyToRun publish | Build & supply chain |
| E3 | [AI-Assisted Engineering That Ships: AGENTS.md, Skills, Architecture Tests & Review Loops](series-4-engineering-practice-ai-native/part-03-ai-assisted-engineering-that-ships.md) | Published | Agent workflows with verification and scope control | AI-assisted delivery |

---

## 4. Canonical ownership matrix

Avoid duplicating the full explanation of a concept in multiple posts. Use the table below
to decide where a concept belongs and link to the canonical article from other contexts.

| Concept | Canonical article | Related articles |
| :--- | :--- | :--- |
| Controllers, validation, Problem Details | A2 | A1, B2, E1 |
| Request context and correlation | C1 | A3, B5, C7 |
| Resilience pipeline and mutation safety | C2 | A3, B2, D2, D3 |
| EF Core concurrency and transaction boundaries | C3 | A4, B2, D5 |
| Transactional outbox | C4 | A4, B2, B3, D5 |
| Cache, idempotency, Lua, rate limiting | C5 | A5, B2, D2, D3 |
| Kafka and stream processing | C6 | A6, B3, D3 |
| Quartz.NET batch orchestration | B4 | A6, B3, D5 |
| OpenTelemetry and health checks | C7 | B5, D4 |
| Benchmark methodology | D1 | D2–D6 |
| Testing strategy | E1 | A7, D1, D3 |
| Build and supply-chain guardrails | E2 | All lab articles |
| Agentic engineering workflow | E3 | Repository governance |

---

## 5. Publication plan

### Phase 0 — Editorial infrastructure (complete)

- Roadmap, study guide, glossary, style guide, templates, evidence protocol.
- Validation script (`scripts/validate_blog.py`) and CI job.
- Diagram standard (PlantUML source + `-nometadata` SVG).
- README and docs index integration.

### Phase 1 — Launch set (complete)

- A1 — system overview.
- B1 — architecture boundaries.
- C1 — request context and correlation.
- D1 — benchmarking honestly.

### Phase 2 — Publication sequence (all 28 articles published)

| Week | Tuesday | Thursday |
| :---: | :--- | :--- |
| 1 | A1 | B1 |
| 2 | A2 | C1 |
| 3 | A3 | C2 |
| 4 | A4 | C3 |
| 5 | A5 | C4 |
| 6 | A6 | C5 |
| 7 | A7 | C6 |
| 8 | B2 | C7 |
| 9 | B3 | D1 |
| 10 | B4 | D2 |
| 11 | B5 | D3 |
| 12 | D4 | D5 |
| 13 | D6 | E1 |
| 14 | E2 | E3 |

All 28 catalog articles are now published and validated.

### Phase 3 — Continuous governance

- Maintain one issue per planned article with owner and status.
- Run `python3 scripts/validate_blog.py` on every pull request.
- Perform a quarterly freshness review for SDK, package, and benchmark drift.
- Update `last_verified` whenever linked code or evidence changes.
- Feed reader questions into FAQ blocks or follow-up articles.

---

## 6. Evidence prerequisites for lab articles

Some Series 3 articles need small measurement additions before publication so claims remain
reproducible:

| Before | Add |
| :--- | :--- |
| D1 | Open-loop k6 arrival-rate scenario and a documented evidence output format; optional histogram reporting for deeper tails |
| D4 | A profiling script that captures `dotnet-counters` / `dotnet-trace` artifacts during the load scenario |
| D5 | Reproducible PostgreSQL `EXPLAIN` captures for keyset and outbox queries (SQLite unit tests do not prove query plans) |
| D6 | A capacity worksheet with explicit assumptions and measured inputs |

---

## 7. Validation and publishing checklist

Before marking an article `published`:

- [ ] Metadata complete; `(series, part)` unique; `devto_tags` has four lowercase tags.
- [ ] Every `code_refs` and `tests` path exists on the current commit.
- [ ] Every command in “Prove it” runs successfully.
- [ ] Evidence record created for performance/chaos claims.
- [ ] Diagram SVG exists and has alt text.
- [ ] No duplication of a canonical article’s full explanation.
- [ ] Standalone voice; no unrelated project references.
- [ ] `python3 scripts/validate_blog.py` passes.
- [ ] Series index and study guide links updated.
- [ ] DEV.to cross-post uses `canonical_url` and the frontmatter tags.
