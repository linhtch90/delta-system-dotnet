# Security Policy

## Supported Versions

The `main` branch receives security fixes.

## Reporting a Vulnerability

Please do not open public issues for security vulnerabilities. Report them privately to the
maintainers (for example via GitHub private vulnerability reporting). Include steps to
reproduce, impact, and affected components. We aim to acknowledge reports promptly and will
coordinate a disclosure timeline with you.

## Security Practices in This Repository

- Services run as non-root in chiseled container images.
- Inputs are validated with data annotations; expected failures return RFC 9457 problems
  with correlation IDs.
- Downstream client retries are disabled for money-mutating requests.
- CI runs `dotnet list package --vulnerable --include-transitive`.
- Keep secrets out of source, compose files, and Kubernetes manifests; use secret managers
  or environment injection in real deployments.
- Dependency versions are centrally managed with committed lock files.
