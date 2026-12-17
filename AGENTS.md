# AGENTS.md — Delta System

Guidance for AI coding agents and human contributors working in this repository.

## Project Overview

Delta System is a .NET 10 / C# 14 financial transaction platform: seven ASP.NET Core services using
classic controllers, four shared libraries, EF Core 10 persistence, Redis primitives,
transactional outbox + Kafka, and Quartz.NET 4 batch orchestration.

## Commands

```bash
dotnet restore Delta.slnx --locked-mode
dotnet format Delta.slnx --verify-no-changes
dotnet build Delta.slnx -c Release --no-restore
dotnet list Delta.slnx package --vulnerable --include-transitive
dotnet test Delta.slnx -c Release --no-build
```

Run a single module:

```bash
dotnet test tests/Delta.IngestionService.Tests/Delta.IngestionService.Tests.csproj -c Release
```

## Non-Negotiable Rules

1. Business endpoints are classic `[ApiController]` classes (no minimal API business routes).
2. Never change shared contracts casually: update `Delta.Common.Domain`, `DeltaJsonContext`,
   and tests together.
3. Keep the four invariants: strict idempotency, risk before mutation, ledger+outbox in one
   transaction, CQRS read isolation.
4. Typed HTTP clients must use `AddDeltaResilience` with retries disabled for mutations.
5. No cross-service project references; shared code belongs in `libs/`.
6. Constructor injection only; `CancellationToken` and `TimeProvider` everywhere.
7. Tests must pass offline without Docker. Update `packages.lock.json` when changing packages.
8. Commits follow Conventional Commits and must be independently green.

## Repository Map

- `libs/` — shared platform libraries.
- `services/` — seven deployable services.
- `tests/` — per-module tests, architecture governance, load/chaos, load scripts.
- `deploy/` — Dockerfile, Kubernetes, observability, Quartz schema notes.
- `docs/` — architecture, guides, ADRs, implementation plan.
- `.agents/` — detailed rules and skills.

## Detailed Rules

See `.agents/rules/dotnet10-standards.md`, `.agents/skills/dotnet-controllers/SKILL.md`, and
`.agents/skills/dotnet-batch-quartz/SKILL.md`.
