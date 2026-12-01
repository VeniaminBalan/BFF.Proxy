# Testing

Categories (NUnit `[Category]`): `Unit` (no deps), `Integration` (in-process, no deps), `Keycloak` (Testcontainers Phase Two Keycloak, needs Docker; CI runs it).

## Integration
- Subclass `Integration/Infrastructure/BffIntegrationTest` (class-level `[Category("Integration")]`). One host per fixture (`OneTimeSetUp`), stubs reset per test.
- Provides `Keycloak` (`FakeKeycloak`, WireMock-based OIDC/JWKS/token/orgs), `Backend` (WireMock; default stub `/api/*` → 200 `backend-ok`), `Factory` (`BffFactory : WebApplicationFactory<Program>`).
- Customise via overrides: `Environment` (default `Development`; use `Production` for cookie/HSTS/AllowedHosts rules), `Settings` (config key→value, applied with `UseSetting`), `CreateContentRoot()` (temp wwwroot, used by `Samples/` tests with `SampleLayout`).
- Helpers: `AnonymousClient()`, `SignedInClientAsync(NewSession(...))` (signs in without a real OIDC round trip via `TestSignIn`; `TestSession.WithoutSessionCsrfToken` simulates a session created before `Csrf:BindToSession` was enabled), `BackendRequests`, `Header(entry, name)`. `BffClient` wraps cookie handling + `GetMeAsync()`.
- `Samples/*SampleTests` build from real `samples/` files; changing a sample's layout/config can break them.

## Keycloak (real)
- `Keycloak/RealKeycloakTests` + `KeycloakEnvironment`; realm `Keycloak/bff-test-realm.json` (copied to output). BFF listens on a real port exposed to the container as `host.testcontainers.internal` so back-channel logout is real.
- Can target an existing realm via `BFF_TEST_KEYCLOAK_URL/REALM/CLIENT_ID/CLIENT_SECRET/USERNAME/PASSWORD` (+ `BFF_TEST_BFF_PORT`, default 5199); admin-API tests are then `Assert.Ignore`d.
