---
title: "Build Guardrails and Supply Chain: Analyzers, Lock Files, Chiseled Images & CI"
series: "series-4-engineering-practice-ai-native"
part: 2
level: "advanced"
status: "published"
last_verified: "2026-12-18"
dotnet_sdk: "10.0.x"
canonical_for: ["build-supply-chain"]
prerequisites: ["series-4/part-01"]
code_refs: ["Directory.Build.props", "Directory.Packages.props", "global.json", "NuGet.config", ".editorconfig", "deploy/docker/Dockerfile.dotnet10", ".github/workflows/ci.yml", "scripts/validate_blog.py"]
tests: ["tests/Delta.Architecture.Tests/ArchitectureTests.cs"]
evidence_commands: ["dotnet restore Delta.slnx --locked-mode"]
devto_tags: ["dotnet", "devops", "docker", "ci"]
---

# Build Guardrails and Supply Chain: Analyzers, Lock Files, Chiseled Images & CI

> A repository’s build rules are production code. This article covers the guardrails that
> keep Delta System building deterministically, safely, and reproducibly on developer
> machines and in CI—including two container pitfalls that only appear in Docker builds.

## TL;DR

- Pin the SDK with `global.json`; manage package versions centrally and commit lock files.
- Enable nullable, analyzers, and warnings-as-errors; verify formatting in CI.
- Audit dependencies for known vulnerabilities in CI.
- Build services with a multi-stage SDK → chiseled non-root runtime Dockerfile.
- ReadyToRun publishing needs RID-aware restore with `PublishReadyToRun=true`.
- Copy `.editorconfig` into the Docker build context so analyzer severities match local/CI.
- Validate documentation and blog metadata in CI alongside code.

## Single source of truth for the toolchain

`global.json` pins the .NET 10 SDK feature band:

```json
{
  "sdk": {
    "version": "10.0.100",
    "rollForward": "latestFeature",
    "allowPrerelease": false
  }
}
```

`NuGet.config` clears default sources, maps all packages to nuget.org, and prevents
unexpected feeds.

## Central package management and lock files

`Directory.Packages.props` declares one version per package:

```xml
<PackageVersion Include="Quartz" Version="4.10.0" />
<PackageVersion Include="Microsoft.EntityFrameworkCore" Version="10.0.16" />
```

`Directory.Build.props` enables:

```xml
<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
<NuGetAudit>true</NuGetAudit>
<NuGetAuditMode>all</NuGetAuditMode>
<NuGetAuditLevel>high</NuGetAuditLevel>
```

Every project commits `packages.lock.json`. CI restores with:

```bash
dotnet restore Delta.slnx --locked-mode
```

If a package reference changes without updating the lock file, locked restore fails. That
turns dependency drift into a visible build failure instead of a surprise runtime change.

Update workflow:

1. Change version in `Directory.Packages.props`.
2. Run `dotnet restore Delta.slnx --force-evaluate` locally to refresh lock files.
3. Build, test, and audit.
4. Commit props + lock files together.

## Analyzers, style, and warnings-as-errors

`Directory.Build.props` sets:

- `Nullable=enable`,
- `TreatWarningsAsErrors=true`,
- `AnalysisLevel=latest-recommended`,
- `EnableNETAnalyzers=true`,
- `EnforceCodeStyleInBuild=true`,
- `Deterministic=true`,
- `ContinuousIntegrationBuild=true` when `CI=true`.

`.editorconfig` defines formatting and analyzer severity overrides. For example, tests are
allowed underscore names, and `CA1848` (LoggerMessage delegates) is downgraded to suggestion
where structured logging templates are acceptable.

CI verifies formatting:

```bash
dotnet format Delta.slnx --verify-no-changes --no-restore
```

This prevents “fix formatting later” churn and keeps diffs focused.

## Container build: chiseled runtime and ReadyToRun

The Dockerfile is multi-stage:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
ARG SERVICE_PROJECT

COPY .editorconfig global.json NuGet.config Directory.Build.props Directory.Packages.props Delta.slnx ./
COPY libs ./libs
COPY services ./services

RUN dotnet restore "${SERVICE_PROJECT}" --locked-mode
RUN dotnet restore "${SERVICE_PROJECT}" \
    -r linux-x64 --force-evaluate --no-cache -p:PublishReadyToRun=true
RUN dotnet publish "${SERVICE_PROJECT}" \
    -c Release -r linux-x64 --self-contained false --no-restore \
    -o /app/publish -p:PublishReadyToRun=true -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics=1
COPY --from=build /app/publish ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet"]
```

### Pitfall 1 — ReadyToRun and RID restore

`PublishReadyToRun=true` needs a runtime identifier (`linux-x64`) and the crossgen runtime
pack. If restore lacks the RID or was not run with `PublishReadyToRun=true`, publish fails
with `NETSDK1094` (missing runtime package) or asset file errors for `net10.0/linux-x64`.

The second restore explicitly requests RID + ReadyToRun before `publish --no-restore`. It
uses `--force-evaluate` because the committed lock files do not encode a production RID.

### Pitfall 2 — `.editorconfig` in Docker context

The Dockerfile originally copied only project/build files. Without `.editorconfig`, analyzer
severity overrides were not applied inside the container, and `CA1848` became an error that
did not occur locally. Copying `.editorconfig` into the build stage fixed the mismatch.

General rule: anything that affects compilation (props, targets, editorconfig, source
generators) must be in the build context.

### Chiseled runtime benefits

- No shell/package manager in the runtime image.
- Non-root user by default (`$APP_UID`).
- Smaller attack surface and image size than SDK/full runtime images.

## CI pipeline

`.github/workflows/ci.yml` runs two jobs:

### Documentation and blog validation

```bash
python3 scripts/validate_blog.py
```

Validates article frontmatter, unique series/part, tags, code and test paths, internal links,
and standalone language.

### Build and verify

```bash
dotnet restore Delta.slnx --locked-mode
dotnet format Delta.slnx --verify-no-changes --no-restore
dotnet build Delta.slnx -c Release --no-restore
dotnet list Delta.slnx package --vulnerable --include-transitive --no-restore
dotnet test Delta.slnx -c Release --no-build --collect:"XPlat Code Coverage" ...
```

Then builds a container image for each service (no push) using the shared Dockerfile with
`--build-arg SERVICE_PROJECT=...`.

Why build images in CI? Dockerfile regressions (missing `.editorconfig`, missing RID,
publish flags) otherwise surface only during release.

## Security and supply chain practices

- Central package management and lock files make dependency changes reviewable.
- `dotnet list package --vulnerable --include-transitive` catches known advisories.
- Non-root container and chiseled base reduce runtime exposure.
- No secrets in repository; compose/k8s files use development defaults.
- Deterministic builds and `ContinuousIntegrationBuild` improve artifact reproducibility.
- Keep `DOTNET_EnableDiagnostics` decision explicit; disable or restrict in hardened prod
  if diagnostic attach is not needed.

## Common failure modes

| Problem | Cause | Fix |
| :--- | :--- | :--- |
| `NU1004` locked restore | Lock file stale | Refresh with `--force-evaluate`, commit lock files |
| `NETSDK1094` ReadyToRun | RID restore missing crossgen pack | Restore with `-r linux-x64 -p:PublishReadyToRun=true` |
| Analyzer error only in Docker | `.editorconfig` not copied | Include `.editorconfig` in build context |
| Vulnerable package | Transitive dependency | Update package version, re-lock, audit |
| CI format failure | Local formatting drift | Run `dotnet format` before commit |
| Docs validation failure | Node script/frontmatter error, broken link | Run `python3 scripts/validate_blog.py` locally |

## Prove it

```bash
dotnet restore Delta.slnx --locked-mode
dotnet format Delta.slnx --verify-no-changes --no-restore
dotnet build Delta.slnx -c Release --no-restore
dotnet list Delta.slnx package --vulnerable --include-transitive --no-restore
python3 scripts/validate_blog.py
```

For container validation locally:

```bash
docker build -f deploy/docker/Dockerfile.dotnet10 \
  --build-arg SERVICE_PROJECT=services/Delta.BatchProcessor/Delta.BatchProcessor.csproj \
  -t delta-batch-processor:local .
```

## Design-defense questions

1. Why does locked restore matter if versions are already centralized?
2. Why does ReadyToRun require a RID-specific restore in addition to a framework restore?
3. Why did copying `.editorconfig` change compiler errors inside Docker?
4. What supply-chain properties do chiseled, non-root images improve?
5. Why audit transitive packages rather than only direct references?
6. What should trigger a dependency update and what evidence should accompany it?

## Next reading

- [Series 4, Part 1 — The Zero-Docker Test Pyramid](part-01-zero-docker-test-pyramid.md)
- [Series 1, Part 5 — Day-2 Operations](../series-1-architecture-of-real-time-fintech/part-05-day-2-operations.md)
- [Contributing guide](../../../CONTRIBUTING.md)

---

*Last verified: 2026-12-18 · .NET SDK 10.0.x*
