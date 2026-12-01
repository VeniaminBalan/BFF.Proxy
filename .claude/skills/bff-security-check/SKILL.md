---
name: bff-security-check
description: Checks a change against BFF.Proxy's security rules (no offline_access, anonymous /bff/me, no tokens to the browser, YARP cookie/Authorization handling, CSRF, redirect validation, cookie hardening, refresh/logout, ticket encryption, reserved prefixes, per-client session scoping). Use when reviewing or finishing a change that touches auth, session, cookies, CSRF, redirects, the YARP proxy, /bff/* endpoints, Program.cs middleware order, or Data Protection/Redis, or when asked for a BFF security check. Maps each rule to its code and guarding tests, runs those tests, and reports held / broken / not covered.
---

# BFF security check

Repo-specific checklist; complements the generic `/security-review`. Report only, don't edit code unless asked.

## Procedure

1. **Scope.** Changed files = `git diff --name-only main...HEAD` plus `git status --short` (or the target the user names).
   No changes, or the user asks for a full check: every rule is in scope.
2. **Map files to rules** with the table below. Any change to `Program.cs` or `BffServiceCollectionExtensions.cs` puts
   rules 1, 4, 7, 8 and the by-hand checks in scope.
3. **Read the enforcing code** for each in-scope rule with Serena (`find_symbol` with `include_body`) and confirm the rule
   still holds. Read the diff hunks first; read whole symbols only where the diff touches them.
4. **Run the guarding test classes in one call**, e.g.
   `dotnet test BFF.Proxy.slnx --filter "FullyQualifiedName~LoginTests|FullyQualifiedName~SessionAndCsrfTests"`.
   Add `FullyQualifiedName~RealKeycloakTests` only if `docker info` succeeds and the change touches login, logout,
   refresh or organizations; otherwise say it was not run.
5. **Report**:

   | # | Rule | Status | Evidence |
   |---|------|--------|----------|
   | 1 | No `offline_access` | held | `BffServiceCollectionExtensions.cs:NNN`; `Login_never_requests_offline_access` passed |

   Status is `held`, `broken`, or `not covered` (rule holds in code but no test guards the changed path). Then list
   broken rules with the failing scenario, and the tests that should be added for `not covered` changes.

## Rules

| # | Rule | Enforced in | Guarding tests |
|---|------|-------------|----------------|
| 1 | Scopes are `openid profile` only; never `offline_access` (Keycloak >= 26.1 drops the SSO session) | OIDC options in `BffServiceCollectionExtensions.AddBffServicesAsync` | `LoginTests.Login_never_requests_offline_access` |
| 2 | `/bff/me` and `/bff/login` are `AllowAnonymous` with a manual `IsAuthenticated` check: anonymous gets 401, never a 302 to Keycloak | `Endpoints/MeEndpoint.cs`, `Endpoints/LoginEndpoint.cs` | `SessionAndCsrfTests.Me_reports_401_for_anonymous_callers_instead_of_redirecting_to_keycloak` |
| 3 | No Keycloak token (access, refresh, id) in any response body or cookie readable by the browser | `MeEndpoint`, `OrgSwitchEndpoint`, cookie options | `SessionAndCsrfTests.Me_never_exposes_tokens`, `OrganizationTests.Switch_updates_the_session_without_handing_tokens_to_the_browser`, `Session_cookie_is_http_only_and_not_readable_by_the_spa` |
| 4 | YARP removes the `Cookie` header, always overwrites `Authorization` with the session token, and `/api/**` requires an authenticated user (route policy defined in code). With `ReverseProxy:RestrictResponseHeaders`, backend `Set-Cookie`, `Access-Control-*`, `Clear-Site-Data` and fingerprinting headers are stripped while the BFF's own values on the same response survive | YARP route and transforms in `AddBffServicesAsync`, `ProxyResponseHeaders.cs` | `ReverseProxyTests` (all), `RestrictedResponseHeadersTests` (all), `BlockedResponseHeadersTests`, `SessionAndCsrfTests.Anonymous_api_calls_are_never_proxied`, `CustomConfigOverrideSampleTests.Route_shape_is_fixed_in_code_and_still_requires_authentication` |
| 5 | CSRF: POST/PUT/PATCH/DELETE from an authenticated session need `X-CSRF-Token` matching the `bff-csrf` cookie (constant-time); `RequireCsrfFormToken()` endpoints (logout) also accept the form field and enforce it even when anonymous; the body is never read for `/api`. With `Csrf:BindToSession`: authenticated requests match the token stored in the server-side ticket (cookie ignored), a new token per login, `__Host-bff-csrf` outside Development, anonymous logout still double-submit | `Csrf/Csrf.cs`, `Csrf/CsrfValidationMiddleware.cs`, `Csrf/CsrfCookieMiddleware.cs`, `OnSigningIn`/`OnValidatePrincipal` in `AddBffServicesAsync`, `LogoutEndpoint` | `SessionAndCsrfTests` (`Unsafe_api_*`, `Safe_api_calls_need_no_csrf_header`, `Csrf_token_is_stable_for_the_session`), `LogoutTests` (`*csrf*`, `Anonymous_cross_site_logout_post_is_rejected`, `Get_logout_is_not_allowed`), `OrganizationTests.Switch_requires_the_csrf_header`, `CsrfTokenTests`, `SessionBoundCsrfTests` (all), `ProductionSessionBoundCsrfTests` (all) |
| 6 | `redirectUri` is a local path or an origin in `Cors:AllowedOrigins`; anything else is a 400 before the Keycloak round trip (login and logout); silent-login failures return to a sanitized URI | `RedirectUriValidator.cs`, `LoginEndpoint`, `LogoutEndpoint`, `OnRemoteFailure` | `RedirectUriValidatorTests`, `LoginTests.Disallowed_redirectUri_is_rejected_before_the_keycloak_round_trip`, `LogoutTests.Logout_with_a_disallowed_redirectUri_is_rejected_and_the_session_survives`, `SplitOriginSampleTests.Login_may_not_return_to_another_origin`, `LoginTests.Failed_silent_login_returns_to_the_spa_instead_of_an_error_page` |
| 7 | Session cookie HttpOnly + SameSite=Lax; Production: `__Host-bff-session`, `Secure` always, secure CSRF cookie, HSTS, unknown Host rejected, dev health endpoints not exposed; CORS only for `Cors:AllowedOrigins` | cookie options in `AddBffServicesAsync`, `Program.cs`, `Extensions.MapDefaultEndpoints`, CORS policy `BffClient` | `ProductionHardeningTests` (all), `SessionAndCsrfTests.Session_cookie_is_http_only_and_not_readable_by_the_spa`, `SplitOriginSampleTests.Other_origins_get_no_cors_grant` |
| 8 | Token refresh within 60 s of expiry; a failed refresh or missing refresh token signs the user out, never forwards a stale token | `OnValidatePrincipal` in `AddBffServicesAsync` | `TokenRefreshTests` (all) |
| 9 | Logout revokes the server-side ticket; back-channel logout validates the logout token (issuer, audience, signature via cached metadata, logout event, no `nonce`) and removes only the matching `sid` | `LogoutEndpoint`, `BackchannelLogoutEndpoint`, `RedisTicketStore` | `LogoutTests.Logout_revokes_the_server_side_session_so_a_copied_cookie_is_useless`, `BackchannelLogoutTests` (all), `RedisTicketStoreTests` (`RemoveBySid_*`, `Remove_also_clears_the_sid_index`) |
| 10 | Tickets encrypted with Data Protection before storage; undecryptable tickets mean "no session" | `RedisTicketStore.cs` | `RedisTicketStoreTests.Tokens_are_encrypted_at_rest`, `RedisTicketStoreTests.Ticket_protected_with_another_key_ring_is_treated_as_no_session` |
| 11 | `/bff`, `/api`, `/health`, `/alive` are never served from wwwroot or the SPA fallback | `UseWhen` around `UseStaticFiles` in `Program.cs`, `Extensions.MapStaticSpaMounts`/`MapSpaFallback` | `MultiSpaSampleTests.Wwwroot_folder_named_*`, `SameOriginSpaSampleTests.Reserved_prefixes_are_never_answered_with_the_spa_shell`, `SameOriginSpaSampleTests.Anonymous_api_call_is_challenged_not_served_the_spa_shell` |
| 12 | Missing/empty `Keycloak:*` or `ReverseProxy:BackendAddress` fails startup. Outside Development, the strict flags `Redis:RequireSecureConnection`, `DataProtection:RequireKeyEncryption` (on by default) and `Cors:StrictOriginValidation` fail startup (before Redis is connected); with them off, only warnings | `AddBffServicesAsync`, `SecurityStartupChecks.cs` | `StartupValidationTests` (all), `KeycloakOptionsTests`, `SecurityStartupChecksTests` |
| 13 | Security headers are on by default (`SecurityHeaders:Enabled`, code default `true`): every response (BFF endpoints, static files, SPA fallback) carries CSP / `X-Frame-Options` / `nosniff` / `Referrer-Policy` / COOP unless already set; placeholders resolve to the Keycloak and allowed origins; `Enabled=false` or empty values opt out | `SecurityHeaders.cs`, `app.UseSecurityHeaders()` in `Program.cs` | `SecurityHeadersTests`, `SecurityHeadersDisabledTests`, `CustomizedSecurityHeadersTests`, `EmptyContentSecurityPolicyTests`, `SecurityHeadersPolicyTests` |

## Check by hand (no test guards these)

- **Per-client session scoping** by `Keycloak:resource`: Data Protection `SetApplicationName("Bff.Proxy:{client}")`,
  Redis `BffSessionCache:{client}:` and `BffDataProtection-Keys:{client}`, dev cookie `bff-session-{client}` with
  `[^A-Za-z0-9_-]` replaced. Tests only assert the `bff-session-` prefix.
- **Hardening flag defaults**: `Csrf:BindToSession`, `ReverseProxy:RestrictResponseHeaders`,
  `Cors:StrictOriginValidation`, `Redis:RequireSecureConnection` stay off by default; `SecurityHeaders:Enabled` and
  `DataProtection:RequireKeyEncryption` are on by default (code default `true` and `true` in `appsettings.json`). Each disabled one still
  warns outside Development (`SecurityStartupChecks.LogWarnings`), and `appsettings.json` lists them with their defaults.
- **Middleware order in `Program.cs`**: configured forwarded headers first; HSTS (Production); `UseSecurityHeaders`; static files behind the
  reserved-prefix `UseWhen`; `UseRouting` → `UseCors("BffClient")` → `UseAuthentication` → `UseAuthorization` →
  `CsrfCookieMiddleware` → `CsrfValidationMiddleware` → `/bff` endpoints → `MapReverseProxy` → SPA mounts → SPA fallback.
- **Forwarded headers** stay opt-in (`ForwardedHeaders:Enabled`) and only trust `KnownProxies`/`KnownNetworks`.
- **Logger categories** `Bff.Proxy.OidcRemoteFailure` and `Bff.Proxy.BackchannelLogout` keep their names (README
  troubleshooting cites them); logs never include tokens or the client secret.
- **Production startup warnings** in `Program.cs` (AllowedHosts `*`, unencrypted Data Protection keys in Redis,
  in-memory session cache) are still emitted.
- **Health endpoint** returns only check names and statuses (`SessionAndCsrfTests.Health_endpoint_reports_statuses_without_details`
  covers the shape; check new health checks don't leak details).

## Maintenance

If a guarding test is renamed, moved or added, update the table in this file in the same change.
