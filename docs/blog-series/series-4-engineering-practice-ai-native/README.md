# Series 4 — Engineering Practice & AI-Native Governance

> How Delta System is built, tested, and maintained: offline-first test design, build and
> supply-chain guardrails, and disciplined AI-assisted engineering.

## Who this is for

- Tech leads and staff engineers
- Maintainers responsible for repository standards and CI
- Teams introducing coding agents into production repositories

## Learning outcomes

By the end of this series you will be able to:

- Design a test pyramid that runs deterministically without Docker while retaining
  integration coverage.
- Encode architecture rules and quality gates in code and CI.
- Explain every repository guardrail: nullable, analyzers, lock files, RID-aware publishes,
  and chiseled images.
- Set up agent workflows with clear scope, verification loops, and human review gates.

## Articles

| Part | Title | Status | Focus |
| :---: | :--- | :---: | :--- |
| 1 | [The Zero-Docker Test Pyramid for Distributed .NET Systems](part-01-zero-docker-test-pyramid.md) | Published | Offline testing and architecture tests |
| 2 | [Build Guardrails and Supply Chain: Analyzers, Lock Files, Chiseled Images & CI](part-02-build-guardrails-and-supply-chain.md) | Published | Build and release safety |
| 3 | [AI-Assisted Engineering That Ships: AGENTS.md, Skills, Architecture Tests & Review Loops](part-03-ai-assisted-engineering-that-ships.md) | Published | Agentic engineering governance |

## Prerequisites

- [Series 2](../series-2-production-dotnet10-deep-dives/README.md) or [Series 3](../series-3-reliability-performance-lab/README.md)
- [Contributing guide](../../../CONTRIBUTING.md)
- [AGENTS.md](../../../AGENTS.md)

## Navigation

- [Editorial roadmap](../00-editorial-roadmap.md)
- [Master study guide](../01-mastery-curriculum-and-study-guide.md)
- [Evidence directory](../evidence/README.md)
