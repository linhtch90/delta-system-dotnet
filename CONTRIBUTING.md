# Contributing to Delta System

Thank you for considering a contribution!

## Development Setup

1. Install the .NET 10 SDK (see `global.json`).
2. `dotnet restore Delta.slnx --locked-mode`
3. `dotnet build Delta.slnx -c Release --no-restore`
4. `dotnet test Delta.slnx -c Release --no-build`

Optional: run `docker compose up -d` for the full infrastructure stack.

## Workflow

1. Open an issue describing the problem or proposal.
2. Create a branch from `main`.
3. Keep changes focused. Follow the standards in `AGENTS.md`,
   `.agents/rules/dotnet10-standards.md`, and the developer guides in `docs/developer-guide/`.
4. Add or update tests. Offline tests must not require Docker.
5. Run the full verification commands above and `dotnet format --verify-no-changes`.
6. Commit with Conventional Commits, e.g. `feat(gateway): add endpoint`.
7. Open a pull request with a clear summary, test evidence, and any ADR updates.

## Contracts and Invariants

- HTTP paths, JSON fields, and status codes must stay compatible unless a breaking change
  is explicitly agreed.
- Preserve the four invariants documented in
  `docs/developer-guide/02-business-domain-and-scenarios.md`.
- Significant design changes require an ADR under `docs/adr/`.

## Code of Conduct

Be respectful, constructive, and focused on technical merit. Harassment or discrimination
is not tolerated.
