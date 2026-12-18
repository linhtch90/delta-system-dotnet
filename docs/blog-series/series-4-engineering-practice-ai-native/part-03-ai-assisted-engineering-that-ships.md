---
title: "AI-Assisted Engineering That Ships: AGENTS.md, Skills, Architecture Tests & Review Loops"
series: "series-4-engineering-practice-ai-native"
part: 3
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["agentic-engineering"]
prerequisites: ["series-4/part-01"]
code_refs: ["AGENTS.md", "CLAUDE.md", ".agents/rules/dotnet10-standards.md", ".agents/skills/dotnet-controllers/SKILL.md", ".agents/skills/dotnet-batch-quartz/SKILL.md", ".agents/skills/delta-blog-authoring/SKILL.md", "tests/Delta.Architecture.Tests/ArchitectureTests.cs"]
tests: ["tests/Delta.Architecture.Tests/ArchitectureTests.cs"]
evidence_commands: ["dotnet test tests/Delta.Architecture.Tests/Delta.Architecture.Tests.csproj -c Release"]
devto_tags: ["dotnet", "ai", "softwareengineering", "architecture"]
---

# AI-Assisted Engineering That Ships: AGENTS.md, Skills, Architecture Tests & Review Loops

> Coding agents are useful when the repository encodes its rules, verification commands, and
> boundaries—and useless when they are asked to guess. This article describes the agent
> operating model used for Delta System: short always-on context, task-specific skills,
> automated guardrails, and a loop that requires verification before completion.

## TL;DR

- Keep a concise root `AGENTS.md` with commands, rules, and a repository map; it is the first
  thing an agent should read.
- Put detailed conventions in rules and task workflows in skills, loaded only when relevant
  (progressive disclosure).
- Make architecture and contract rules executable as tests so agents cannot “forget” them.
- Require every change to pass format, build, tests, and docs validation before claiming
  completion.
- Keep human ownership of scope, security, and architectural decisions; agents never push
  without explicit request.

## Why context engineering is part of engineering

An agent editing a repository needs four things:

1. **How to build and test** (exact commands, no guessing).
2. **What rules are non-negotiable** (controller-only API, invariants, no cross-service
   references).
3. **Where things live** (repository map, file conventions).
4. **How to verify** (test suites, validators, expected behavior).

Without that context, the agent produces plausible code that violates local conventions,
misses tests, or introduces new patterns. With it, the output becomes reviewable.

## Repository context hierarchy

Delta uses layered context:

| File | Always loaded? | Content |
| :--- | :---: | :--- |
| `AGENTS.md` | Yes | Commands, eight non-negotiable rules, repository map, links to detailed rules |
| `CLAUDE.md` | Yes | Points to `AGENTS.md` and key reminders |
| `.agents/rules/dotnet10-standards.md` | On demand | API style, project hygiene, context, persistence, batch, testing, commits |
| `.agents/skills/dotnet-controllers/SKILL.md` | Task-specific | Workflow for adding a classic controller endpoint |
| `.agents/skills/dotnet-batch-quartz/SKILL.md` | Task-specific | Workflow for adding a Quartz job and schedule |
| `.agents/skills/delta-blog-authoring/SKILL.md` | Task-specific | Workflow for writing/validating a blog article |
| `.github/copilot-instructions.md` | Tool-specific | Compact repetition of key rules |

Design principles:

- **Short root file.** Every token always in context is expensive; keep `AGENTS.md` focused
  on commands, rules, and navigation.
- **Progressive disclosure.** Put detailed workflows in skills loaded when the task matches.
- **Single source of truth.** Rules reference real files and commands; avoid contradicting
  copies.

## Skills encode workflows, not prose

A skill is a repeatable procedure. The controller skill, for example:

1. Add request/response records to `Delta.Common.Domain` and register them in
   `DeltaJsonContext`.
2. Implement logic in a service with constructor injection and `CancellationToken`.
3. Add a classic `[ApiController]` action with attribute routes.
4. Throw `DeltaBusinessException` for expected rejections.
5. Use `AddDeltaResilience` for downstream clients (retry off for mutations).
6. Add `WebApplicationFactory<Program>` tests.
7. Run module tests and `Delta.Architecture.Tests`.

This reduces variation and prevents agents from inventing minimal API routes or new error
shapes.

## Guardrails that do not depend on agent memory

Rules in prose can be ignored; automated checks cannot:

- **Architecture tests** enforce controller base class, attribute routes, no direct
  `DbContext` in controllers, no cross-service assembly references, constructor-only
  injection.
- **Analyzers + warnings-as-errors** enforce nullable safety, style, and common bug patterns.
- **Formatting verification** keeps diffs clean.
- **Locked restore + vulnerability audit** protects dependencies.
- **Blog validator** enforces frontmatter, links, code references, and standalone language.
- **Unit/integration/chaos tests** protect the four financial invariants.

The rule of thumb: if a constraint matters, encode it as a test or build check, then mention
it in agent docs.

## The change loop

A reliable agent workflow:

1. **Read** `AGENTS.md`, the relevant rule/skill, and the files to change.
2. **Plan** the smallest coherent change; identify tests to add.
3. **Implement** code and tests together.
4. **Verify** with the same commands CI uses:

```bash
dotnet format Delta.slnx --verify-no-changes --no-restore
dotnet restore Delta.slnx --locked-mode
dotnet build Delta.slnx -c Release --no-restore
dotnet test Delta.slnx -c Release --no-build
python3 scripts/validate_blog.py   # when docs change
```

5. **Review** `git diff` for unintended scope, secrets, and generated files.
6. **Commit** with Conventional Commits; do not push unless explicitly requested.

A verification loop that fails should be fixed before reporting completion. “Should work” is
not a status.

## Failure cases and how the setup catches them

| Agent failure mode | Guardrail |
| :--- | :--- |
| Adds minimal API business routes | Architecture tests + controller skill |
| References one service from another | Architecture tests fail build |
| Changes shared contract without JSON context/test update | Domain serialization tests; review |
| Retries money-mutating HTTP calls | Code review + resilience defaults; skill rule |
| Forgets `CancellationToken` / `TimeProvider` | Analyzer/code review; conventions in rules |
| Writes plausible article links to missing files | `scripts/validate_blog.py` |
| Claims tests pass without running | CI + explicit verification requirement |
| Overwrites unrelated changes | Small-scope instructions; review `git diff` |

No guardrail is complete; architecture tests are only as good as the rules they encode, and
tests only cover implemented scenarios.

## Human ownership and review

Agents should not own:

- production credentials and secret handling,
- scope decisions (what to build and why),
- breaking public contract changes without approval,
- pushes, releases, or destructive Git operations without explicit instruction,
- security-sensitive dependency or infrastructure changes without review.

A practical review checklist for agent-authored changes:

- Does the change match the requested scope?
- Are invariants preserved and tested?
- Are new files/classes following repository structure?
- Are error responses and status codes consistent?
- Are dependencies justified and lock files updated?
- Are docs/blog claims backed by code and evidence?

## Measuring effectiveness

Useful signals:

- CI pass rate on first attempt,
- review comments per change,
- escaped defects (tests added after regressions),
- time to implement a standard change (new endpoint, new job),
- whether verification commands were actually run before completion.

Avoid vanity metrics like lines generated; quality is verified behavior.

## Prove it

```bash
dotnet test tests/Delta.Architecture.Tests/Delta.Architecture.Tests.csproj -c Release
python3 scripts/validate_blog.py
```

Run the repository-standard verification commands above after any significant agent-assisted
change.

## Design-defense questions

1. Why is a short root `AGENTS.md` preferable to a giant always-on document?
2. What should be a skill versus a rule versus a test?
3. How do architecture tests reduce review burden?
4. Which decisions should remain explicitly human-owned?
5. How would you measure whether agent assistance improves or harms delivery quality?
6. Why should docs/blog validation be part of agent verification?

## Next reading

- [Series 4, Part 1 — The Zero-Docker Test Pyramid](part-01-zero-docker-test-pyramid.md)
- [Series 4, Part 2 — Build Guardrails and Supply Chain](part-02-build-guardrails-and-supply-chain.md)
- [AGENTS.md](../../../AGENTS.md) · [Editorial roadmap](../00-editorial-roadmap.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
