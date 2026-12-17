# .NET 10 / C# 14 Standards for Delta System

## API style
- All business endpoints are classic `[ApiController]` classes deriving from `ControllerBase`
  under a service's `Controllers/` folder. Never add minimal API business handlers.
- Attribute routes only. Return typed results; map replay/status semantics explicitly.
- Validation errors are produced by the shared invalid-model-state factory.

## Project hygiene
- Target `net10.0`, C# 14, nullable enabled, file-scoped namespaces.
- Warnings are errors; never suppress analyzer warnings without a documented reason.
- Central Package Management only; update `Directory.Packages.props` and restore lock files
  (`dotnet restore --locked-mode` must pass).
- Do not add package references without a vulnerability audit.

## Domain and contracts
- Immutable records in `Delta.Common.Domain`; sealed record hierarchies for decisions.
- Serialization uses `DeltaJson.Options` / `DeltaJsonContext`. Update the context when adding
  a shared record.
- Put validation attributes on positional record parameters, not `[property:]`, for .NET 10.

## Context, async, and resilience
- Flow `RequestContext` through `RequestContextHolder`; clean scopes up deterministically.
- Accept and pass `CancellationToken` everywhere; use `TimeProvider` instead of static time.
- Typed HTTP clients use `AddDeltaResilience`. Disable retries for money-mutating calls.
- Use linked `CancellationTokenSource` deadlines for parallel fan-out.

## Persistence and messaging
- Writers use explicit transactions with `BeginTransactionAsync` and `CommitAsync`.
- Outbox events are staged through `TransactionalOutboxPublisher` in an active transaction.
- Use `IDbContextFactory` for parallel/multi-context work; never share a `DbContext` across
  threads or long-lived scopes.
- PostgreSQL-specific SQL is allowed for `SKIP LOCKED`, upserts, and keyset queries; provide
  SQLite-compatible paths for tests.

## Batch orchestration
- Use Quartz.NET 4 for scheduling, triggers, clustering, and typed one-off jobs.
- Keep batch execution semantics (metadata, staging, checkpoints, DLQ, settlement) in
  `Delta.BatchProcessor`; use `IDbContextFactory<BatchDbContext>`.

## Testing
- Every behavior change includes tests. Offline tests must not require Docker.
- Keep architecture tests passing (controller conventions, constructor injection,
  no cross-service references).
- Guard expensive log arguments with `IsEnabled`.

## Commits
- Conventional Commits, atomic and independently green.

## Security and hygiene
- No secrets in code or manifests. Treat templates as environment configuration.
