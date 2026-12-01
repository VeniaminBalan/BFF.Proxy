# Task completion

1. `dotnet build BFF.Proxy.slnx` — no new warnings (NUnit.Analyzers runs on tests).
2. `dotnet test BFF.Proxy.slnx --filter "TestCategory!=Keycloak"`; also run the full `dotnet test BFF.Proxy.slnx` when Docker is available and the change touches OIDC, session, refresh, logout or org flows (CI always runs it).
3. Add/adjust tests in the matching layer (see `mem:testing`): security behavior (CSRF, cookies, redirects, token handling) needs an integration test.
4. Update `README.md` (endpoints table, config tables, troubleshooting) for user-visible behavior/config changes.
No formatter/linter is configured beyond the compiler and analyzers.
