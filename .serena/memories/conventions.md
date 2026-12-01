# Conventions

- New endpoint: `BFF.Proxy/Endpoints/<Name>Endpoint.cs`, `public static class <Name>Endpoint` with `Map<Name>Endpoint(this IEndpointRouteBuilder)`, route under `/bff/`, call it from `Program.cs` before `MapReverseProxy()`. Add a row to README "Endpoints" table.
- Service registration goes in `AddBffServicesAsync` (or a sibling `*Extensions.cs` with `Add.../Use...` pair, e.g. `ForwardedHeadersExtensions`); `Program.cs` stays a list of wiring calls.
- Config: required settings fail fast at startup (`ValidateOnStart` / `InvalidOperationException`); empty strings count as missing (appsettings.json ships empty placeholders). Opt-in features use a `<Section>:Enabled` flag. Production-only risks get a startup `LogWarning` in `Program.cs`, not a hard failure.
- Security hardening that could break an existing deployment goes behind a flag that is **off by default** (defaults set in code and listed in `appsettings.json`). Exceptions chosen by the owner: `SecurityHeaders:Enabled` and `DataProtection:RequireKeyEncryption` default to **true** (documented as breaking upgrades with an opt-out). Outside Development, a flag left off logs a warning (`SecurityStartupChecks.LogWarnings`); "strict" flags turn their check into a startup failure (`SecurityStartupChecks.ThrowIfStrictChecksFail`). Development is always exempt. Add new flags to the README "Production hardening flags" table.
- Fixed app behavior (YARP route shape, auth policy) is defined in code, not config; only environment-varying values (backend address) come from config.
- Named HttpClients: `KeycloakClient` (base = realm authority + `/`, use realm-relative paths), `KeycloakHealthClient`, `ProxiedBackendHealthClient`.
- Comments explain why (security reasoning, Keycloak quirks, ordering), often citing README sections; not what.
- Problem responses: invalid `redirectUri` → 400 before any Keycloak round trip (`RedirectUriValidator`: local path or origin in `Cors:AllowedOrigins`).
- User-visible behavior/config changes are documented in `README.md` (and `BFF_CLIENT_SETUP.md` if the SPA contract changes, `samples/` if downstream images are affected).
- Tests: snake_case sentence names (`Logout_without_csrf_token_is_rejected_and_the_session_survives`), `Assert.Multiple`, constraint model (`Assert.That(x, Is...)`).
