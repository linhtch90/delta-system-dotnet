# Delta System Copilot Instructions

- Use classic `[ApiController]` controllers for all business endpoints.
- Target .NET 10 / C# 14 with nullable enabled and warnings as errors.
- Follow `.agents/rules/dotnet10-standards.md`.
- Keep commits Conventional; do not introduce secrets.
- Run `dotnet format --verify-no-changes`, `dotnet build -c Release`, and `dotnet test -c Release`.
