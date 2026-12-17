# CLAUDE.md — Delta System

Read `AGENTS.md` first. It contains the build/test commands, repository map, and rules for
AI agents. Detailed standards are in `.agents/rules/dotnet10-standards.md` and skills in
`.agents/skills/`.

Key reminders:
- Classic `[ApiController]` endpoints only.
- Target .NET 10, nullable enabled, warnings as errors, central package management.
- Preserve idempotency, risk-before-mutation, transactional outbox, and CQRS invariants.
- Run `dotnet format --verify-no-changes`, `dotnet build -c Release`, and
  `dotnet test -c Release` before considering work complete.
