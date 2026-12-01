# BFF.Proxy core

Keycloak (Phase Two orgs) backend-for-frontend: owns OIDC code flow, keeps tokens server-side, browser holds only an HttpOnly session cookie; YARP proxies `/api/**` to one backend with Bearer attached. Ships as a Docker image (ghcr), customised downstream via `samples/`. Git submodule of a parent repo (see `Directory.Packages.props` comment).

## Source map
- `BFF.Proxy/` (single Web project, the whole app)
  - `Program.cs` — pipeline wiring only; `public partial class Program` exists for `WebApplicationFactory`.
  - `BffServiceCollectionExtensions.cs` — `AddBffServicesAsync`: Keycloak options validation, Redis vs in-memory cache (`SessionCacheMode`), Data Protection, CORS policy `BffClient`, cookie+OIDC auth, proactive refresh (`OnValidatePrincipal`), YARP route/cluster (defined in code, not config), health checks.
  - `Extensions.cs` — Aspire-style service defaults (OTel, `/health` `/alive`), plus `MapStaticSpaMounts` / `MapSpaFallback` (wwwroot SPA hosting, auto-mounts subdirs with `index.html`).
  - `Endpoints/<Name>Endpoint.cs` — one `/bff/*` endpoint each.
  - `Csrf/` — double-submit token: cookie middleware, validation middleware, `RequireCsrfFormToken()` metadata.
  - `RedisTicketStore.cs` (encrypted tickets + `bff-sid:{sid}` index for back-channel logout), `RedirectUriValidator.cs`, `KeycloakOptions.cs`, `ForwardedHeadersExtensions.cs`, `HealthChecks.cs`.
  - Opt-in hardening: `SecurityHeaders.cs` (CSP/clickjacking middleware), `ProxyResponseHeaders.cs` (YARP response-header restriction), `SecurityStartupChecks.cs` (strict checks + warnings for Redis/DP/CORS and flags left off). Session-bound CSRF (`Csrf:BindToSession`) lives in `Csrf/`.
- `BFF.Proxy.Tests/` — NUnit; details in `mem:testing`.
- `samples/` — downstream images (static SPA, multi-SPA, split-origin, config override); integration tests build from these real files.
- Docs: `README.md` (design doc, endpoints table, troubleshooting), `BFF_CLIENT_SETUP.md` (React SPA wiring).

## Invariants (do not break)
- Namespaces differ: app code `Bff.Proxy[.Csrf|.Endpoints]`; `Extensions.cs`, tests use `BFF.Proxy[...]`.
- Middleware order in `Program.cs`: configured forwarded headers first → HSTS (prod) → `UseSecurityHeaders` (on by default; no-op when `SecurityHeaders:Enabled=false`) → default endpoints → static files (excluded for `/bff`, `/api`, `/health`, `/alive`) → routing → CORS → authN → authZ → CSRF cookie → CSRF validation → endpoints → reverse proxy → SPA mounts → SPA fallback.
- Never request `offline_access` (Keycloak ≥26.1 drops the SSO session); scopes are `openid profile` only.
- `/bff/me` and `/bff/login` are `AllowAnonymous` + manual `IsAuthenticated` check; `RequireAuthorization` would 302 to Keycloak instead of 401.
- Session state is scoped per Keycloak client id (`Keycloak:resource`): DP app name `Bff.Proxy:{client}`, Redis `BffSessionCache:{client}:` / `BffDataProtection-Keys:{client}`, dev cookie `bff-session-{client}`; prod cookie `__Host-bff-session`.
- YARP transforms: strip `Cookie`; always overwrite `Authorization` with the session access token (never pass client's).
- CSRF validation applies to unsafe methods only when authenticated or endpoint has `RequireCsrfFormToken()` (logout); form body is read only for opted-in endpoints, never for `/api`.
- Logger categories `Bff.Proxy.OidcRemoteFailure`, `Bff.Proxy.BackchannelLogout` are cited in README troubleshooting; keep names.
- `/bff/orgs/switch` must not return Keycloak tokens to the browser.

## Further memories
- Toolchain, packages, CI/Docker: `mem:tech_stack`
- Build/test/run commands and Windows shell notes: `mem:suggested_commands`
- Code style, endpoint/config patterns, docs expectations: `mem:conventions`
- Test layers, categories, integration-test base class, env vars for real Keycloak: `mem:testing`
- What to run before declaring a task done: `mem:task_completion`
