# BFF.Proxy

Keycloak (Phase Two) backend-for-frontend: the BFF runs the OIDC code flow, keeps tokens server-side
(Redis or in-memory), gives the browser only an HttpOnly session cookie, and proxies `/api/**` to one
backend with the Bearer token attached (YARP). It ships as a Docker image that downstream images extend (`samples/`).

- `BFF.Proxy/` holds the whole app (single Web project). `Program.cs` only wires things up; services are in
  `BffServiceCollectionExtensions.cs` and endpoints in `Endpoints/`.
- `BFF.Proxy.Tests/` is NUnit (`Unit`, `Integration`, `Keycloak` categories).
- `README.md` is the design doc (endpoints, config, troubleshooting). `BFF_CLIENT_SETUP.md` covers SPA wiring.

## Commands

- Build: `dotnet build BFF.Proxy.slnx`
- Tests without Docker: `dotnet test BFF.Proxy.slnx --filter "TestCategory!=Keycloak"`
- All tests (CI runs these; the `Keycloak` category starts a real Keycloak via Testcontainers and needs Docker): `dotnet test BFF.Proxy.slnx`
- One class: `dotnet test BFF.Proxy.slnx --filter "FullyQualifiedName~LogoutTests"`
- Run: `dotnet run --project BFF.Proxy` (http://localhost:5000, Development). Keycloak and backend settings go in the
  gitignored `BFF.Proxy/appsettings.Development.json`. Startup fails if `Keycloak:*` or `ReverseProxy:BackendAddress` is missing.
- Docker: `docker compose up --build` (BFF + Redis, reads `.env`; see `.env.example`)

## Gotchas

- Two namespaces: app code is `Bff.Proxy` (`.Csrf`, `.Endpoints`); `Extensions.cs` and the tests are `BFF.Proxy`.
- Package versions live only in `Directory.Packages.props` (central package management). Don't put a `Version` on `PackageReference`.
- Middleware order in `Program.cs` matters: configured forwarded headers come first; the CSRF middlewares run after
  `UseAuthentication`/`UseAuthorization` and before the endpoints and the reverse proxy.
- Never add the `offline_access` scope. Since Keycloak 26.1 it drops the SSO session (README "Do not request `offline_access`").
- `/bff/me` and `/bff/login` must stay `AllowAnonymous` with a manual check. `RequireAuthorization` would 302 to Keycloak instead of returning 401.
- Session state is isolated per Keycloak client id (`Keycloak:resource`): the Data Protection app name, Redis prefixes and the
  dev cookie name. Preserve this isolation when changing session or cookie code.
- YARP strips the `Cookie` header and always overwrites `Authorization` with the session token. Keycloak tokens never go to the browser.
- The YARP route and auth policy are defined in code on purpose; only the backend address comes from config.
- README troubleshooting cites the logger categories `Bff.Proxy.OidcRemoteFailure` and `Bff.Proxy.BackchannelLogout`. Don't rename them.
- Git stores files with LF line endings (`core.autocrlf` gives a CRLF working copy). Don't convert line endings.

## Conventions

- New endpoint: add `Endpoints/<Name>Endpoint.cs` as a `public static class` with `Map<Name>Endpoint`, routed under `/bff/`
  and mapped in `Program.cs` before `MapReverseProxy()`. Add it to the README endpoints table.
- Required config fails fast at startup (empty counts as missing). Opt-in features use `<Section>:Enabled`. Production-only
  risks get a startup warning in `Program.cs`.
- Integration tests subclass `BffIntegrationTest` (fake Keycloak + WireMock backend). Override `Settings`/`Environment`
  for config. Test names are snake_case sentences.
- Comments explain why (security, Keycloak quirks, ordering), not what.
- Document user-visible behavior and config in `README.md`.

## Delegation

- Hand non-trivial C# work to the `dotnet` agent (`.claude/agents/dotnet.md`): new features, endpoints, middleware or options,
  refactors across files, package changes, and fixing failing builds or tests. Give it the goal, the relevant files or symbols,
  and any constraints; relay its report (changes, test results, what it didn't verify).
- Do small, local edits yourself (a few lines in one file, a comment, a config value), as well as docs, `.vscode`, workflows
  and Docker files.
- If you are the `dotnet` agent, ignore this section and do the work.
- Before finishing a change to auth, session, cookies, CSRF, redirects or the proxy, run the `bff-security-check` skill
  (`.claude/skills/bff-security-check/`). It maps each security rule to its code and guarding tests.

## Serena

Serena MCP is set up for this repo with the C# language server.
- Project knowledge is in Serena memories (`.serena/memories/`, versioned). Read `core` first, then the memories it points to.
- Use Serena's symbolic tools (`get_symbols_overview`, `find_symbol`, `find_referencing_symbols`, `rename_symbol`) to explore and refactor C#.
- When a stable, non-obvious convention changes, update the matching memory (rules in `memory_maintenance`), not this file.
