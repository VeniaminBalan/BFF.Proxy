# BFF Proxy

[![Build & tests](https://github.com/VeniaminBalan/BFF.Proxy/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/VeniaminBalan/BFF.Proxy/actions/workflows/build.yml?query=branch%3Amain)
[![Publish Docker image](https://github.com/VeniaminBalan/BFF.Proxy/actions/workflows/docker-publish.yml/badge.svg)](https://github.com/VeniaminBalan/BFF.Proxy/actions/workflows/docker-publish.yml)

## What problem this solves

A public, browser-hosted SPA can't hold a [Keycloak](https://www.keycloak.org/) client secret, and
any token it stores in memory, `localStorage`, or `sessionStorage` is reachable by any script
running on the page (an XSS bug, a compromised dependency, a browser extension). Handing the SPA
an OAuth access token at all means that token is one XSS away from being stolen.

The **Backend-for-Frontend (BFF) pattern** removes that exposure entirely: the SPA never sees an
access token, a refresh token, or an ID token. Instead, a server-side component - this project -
performs the OAuth/OIDC dance with Keycloak on the SPA's behalf, keeps the tokens in a
server-side session store, and talks to the browser using nothing but an `HttpOnly` session
cookie. The SPA calls the BFF; the BFF calls Keycloak and the downstream API; the browser never
holds a bearer token.

Multi-tenant organization support (the `org` claim, `/bff/orgs*` endpoints) relies on the
[Phase Two](https://phasetwo.io/) Keycloak extension for organizations.

This also happens to solve the SPA's CORS problem: instead of the browser calling multiple
origins (Keycloak, the resource API), it only ever talks to one origin (the BFF), which then fans
out server-side.

## High-level architecture

```
Browser (SPA)
   |  HttpOnly session cookie only - no tokens ever reach the browser
   v
BFF.Proxy  (this project)
   |  - Owns the OAuth Authorization Code flow with Keycloak
   |  - Stores access/refresh/id tokens server-side (Redis)
   |  - Attaches Bearer token to proxied requests (YARP)
   v
Resource API <---- Keycloak (Phase Two organizations)
```

Nothing in the SPA's JS ever constructs a Keycloak URL, holds a client secret, or reads a JWT.
Every `/bff/*` call the SPA makes rides on `withCredentials: true` so the session cookie is sent
automatically; every `/api/*` call is transparently proxied through to the resource API with a
Bearer token attached server-side.

## Request flow

1. **Login** - SPA redirects the browser to `GET /bff/login`. If there's no BFF session yet, the
   endpoint issues an OIDC challenge, which redirects to Keycloak's login page. Keycloak redirects
   back to the BFF's OIDC callback with an authorization code. ASP.NET Core's OpenID Connect
   handler exchanges the code for tokens (`SaveTokens = true`) and signs the user into a cookie
   session backed by Redis (`RedisTicketStore`).
2. **Session cookie only** - From here on, the browser only ever holds the `bff-session-{client}` (dev, e.g.
   `bff-session-todo-api`) / `__Host-bff-session` (prod) cookie: `HttpOnly`, `SameSite=Lax`, `Secure` in production. The
   actual tokens live server-side in Redis, keyed by the cookie's opaque session id.
3. **Calling the API** - The SPA calls `/api/**` on the BFF's own origin. YARP proxies the request
   to the resource API, and a request transform pulls the access token out of the current cookie
   session and attaches it as `Authorization: Bearer <token>` before forwarding.
4. **Token refresh** - Before any of that happens, a cookie `OnValidatePrincipal` hook checks
   whether the access token is within 60 seconds of expiring and, if so, silently exchanges the
   refresh token for a new one and re-persists the session - so a stale/expired token is never
   forwarded to the API and the user is never bounced back to a login screen just because their
   access token expired mid-session.
5. **Organization switching** - Because the org context lives in a Keycloak "Phase Two"
   organization claim on the JWT, switching organizations means Keycloak has to mint a *new* JWT
   with a different `org` claim. `/bff/orgs/switch` calls Keycloak's Phase Two API to switch the
   active organization, refreshes the token to get the updated claim, and patches the cached
   session's claims in place so `/bff/me` reflects the new organization immediately.
6. **Logout** - `POST /bff/logout` (with the CSRF token) clears both the cookie and the OIDC session
   and redirects through Keycloak's end-session endpoint. Keycloak also calls `/bff/logout/backchannel` directly
   (OIDC back-channel logout) when a session ends anywhere - e.g. the user logs out from a
   different app in the same realm - so the BFF can kill the matching Redis session even without
   browser involvement.

## Endpoints

| Endpoint | Method | Auth | Purpose |
|---|---|---|---|
| `/bff/login` | GET | anonymous | Starts (or silently reuses) the login flow. `?prompt=none` supports silent SSO checks; `?prompt=select_account` forces Keycloak's account chooser. `?redirectUri=` controls where the browser lands afterward: a local path, or an absolute URL on an origin in `Cors:AllowedOrigins`; anything else is a `400` problem response (logged as a warning), returned before the Keycloak round trip. Omitted means `/`. |
| `/bff/me` | GET | anonymous* | "Am I logged in?" probe. Returns `401` if not authenticated (deliberately `AllowAnonymous` + a manual check - see below), otherwise the user's claims and the current CSRF token. |
| `/bff/logout` | POST | CSRF token | Clears the local cookie session and redirects through Keycloak's end-session endpoint. Send the token as the `csrfToken` form field (a top-level form submit, see [BFF_CLIENT_SETUP.md](BFF_CLIENT_SETUP.md)) or the `X-CSRF-Token` header; optional `redirectUri` field, same rules as login (a rejected one is a `400` and the user stays logged in). `GET` returns `405`. |
| `/bff/logout/backchannel` | POST | anonymous (Keycloak-only) | OIDC back-channel logout callback. Validates the `logout_token` JWT (issuer, audience, signature, no `nonce`, has a logout event) and removes the matching session from Redis by Keycloak's session id (`sid`). |
| `/bff/orgs` | GET | required | Lists the organizations the current user belongs to (proxies to Keycloak Phase Two). |
| `/bff/orgs/switch` | PUT | required | Switches the user's active organization, refreshes the token to pick up the new `org` claim, and re-signs the cookie session. |
| `/bff/health` | GET | anonymous | Aggregated readiness check (Redis, Keycloak reachability, proxied backend reachability). Returns only check names and statuses (details are logged), and reuses one result for 5 seconds. |
| `/api/**` | any | required (per route policy) | Reverse-proxied to the resource API via YARP, with the access token attached server-side. |

\* `/bff/me` and `/bff/login` are `AllowAnonymous` on purpose: if they required authorization,
hitting them unauthenticated would trigger an automatic 302 challenge to Keycloak (the default
challenge scheme) instead of a clean `401`/redirect-with-context that the SPA can react to in
JS. Each endpoint does its own manual `context.User.Identity.IsAuthenticated` check instead.

Each endpoint lives in its own file under `Endpoints/`, registered as an
`IEndpointRouteBuilder` extension method (`MapOrgsEndpoint()`, `MapMeEndpoint()`, etc.) and wired
up in `Program.cs`.

## Cross-cutting concerns

### Session storage - Redis (`RedisTicketStore`)

The cookie itself only carries an opaque key; the actual `AuthenticationTicket` (claims + tokens
+ expiry) is serialized into Redis (`ITicketStore`/`RedisTicketStore`). This is what makes the BFF
horizontally scalable (any instance can serve any request) and is also how back-channel logout
works: Keycloak's `sid` claim is indexed in Redis (`bff-sid:{sid} -> session key`), so a
server-to-server logout call can find and kill the right session without a browser involved.

**Several BFF instances side by side.** Each instance scopes its session state by its Keycloak client
(`Keycloak:resource`): the dev cookie is `bff-session-{client}`, the Redis prefix is
`BffSessionCache:{client}:`, and Data Protection uses `SetApplicationName("Bff.Proxy:{client}")`.
This matters because cookies are not scoped by port: on `localhost`, `localhost:6080` and
`localhost:6090` share one cookie jar, so two BFFs using the same cookie name, Redis prefix and
Data Protection keys will accept each other's sessions (wrong client, wrong audience, no `org`
claim). In production `__Host-` cookies are host-only, so separate hostnames never collide; two BFFs
on one host under different paths would, because `__Host-` forces `Path=/`. In dev, characters outside
`[A-Za-z0-9_-]` in the client id are replaced with `_` in the cookie name.

**Upgrading:** the Data Protection application name, Redis prefix and dev cookie name all changed, so
existing sessions become invalid once (users are logged out and must sign in again).

**Tickets are encrypted.** `RedisTicketStore` encrypts each ticket with Data Protection before writing
it, so a Redis dump or backup alone does not expose users' Keycloak tokens. Tickets written by older
versions can't be decrypted and are treated as "no session" - upgrading logs everyone out once.

### Data Protection keys

The Data Protection key ring decrypts the session cookie, the OIDC state and the encrypted tickets.

| Setting | Effect |
|---|---|
| *(Redis configured, nothing else)* | Keys are stored in Redis under `BffDataProtection-Keys:{client}`, shared by all instances and kept across restarts. They are **not** encrypted, so whoever can read Redis can still decrypt the tickets. Outside Development the BFF **refuses to start** in this setup (see `RequireKeyEncryption`). |
| `DataProtection:KeysPath` | Keys are stored in this directory instead (mount a shared volume when running several instances). Keeps them out of Redis. |
| `DataProtection:CertificatePath` (+ `DataProtection:CertificatePassword`) | A PFX used to encrypt the keys at rest, wherever they are stored. Required outside Development when Redis is used. |
| `DataProtection:RequireKeyEncryption` | Default **`true`**. When Redis is used, startup fails outside Development unless `DataProtection:CertificatePath` is set. This also applies with `KeysPath`. Set it to `false` to opt out; the BFF then only logs a warning (Production) about unencrypted keys in Redis. |

**Upgrading:** this check is on by default. A Production (or Staging) deployment that uses Redis
without `DataProtection:CertificatePath` fails at startup with "DataProtection:RequireKeyEncryption
is on, but …". Mount a PFX and set `DataProtection__CertificatePath` (and
`DataProtection__CertificatePassword`), or set `DataProtection__RequireKeyEncryption=false` to keep
the old behavior.

Without Redis and without `KeysPath`, keys use the ASP.NET Core default location, which in a
container is lost on restart (every user is logged out).

**Treat Redis as a credential store.** Reading it yields the session tickets (and, with the default
setup, the keys that decrypt them). Being able to write to it is worse: an attacker could plant a
key in the key ring and forge sessions. Encrypting the keys with a certificate protects them from
being read but doesn't stop that. So in production:
- require a password and TLS on the Redis connection,
- keep Redis on a private network, and
- prefer `DataProtection:KeysPath` (a volume only the BFF can write) if other services share that
  Redis.

`Redis:RequireSecureConnection=true` makes startup fail outside Development unless
`ConnectionStrings:Redis` has a `password` and `ssl=true`, e.g.
`redis.internal:6380,password=…,ssl=true,abortConnect=false`. Even with the flag off, an insecure
connection logs a warning outside Development.

### Proactive token refresh

Configured on the cookie handler's `OnValidatePrincipal` event
(`BffServiceCollectionExtensions.cs`): on every request, if the stored access token is within 60
seconds of expiring, the BFF exchanges the refresh token for a new one *before* the request
continues, updates the session in Redis, and lets the request proceed with a fresh token. If the
refresh fails (refresh token itself expired/revoked), the session is rejected and signed out
rather than silently forwarding a dead token to the API.

### CSRF protection (double-submit cookie)

`SameSite=Lax` on the session cookie blocks classic cross-site form-based CSRF, but it's not a
complete defense on its own, so the BFF layers a double-submit CSRF token on top
(`Csrf/CsrfCookieMiddleware.cs`, `Csrf/CsrfValidationMiddleware.cs`):

- A non-`HttpOnly` `bff-csrf` cookie is issued for every authenticated session.
- Because the BFF and SPA run on different origins in dev, the SPA can't read that cookie
  directly via `document.cookie` - so the same value is also returned in the `/bff/me` response
  body as `csrfToken`.
- The SPA echoes that value back via the `X-CSRF-Token` header on state-changing requests
  (`POST`/`PUT`/`PATCH`/`DELETE`).
- The BFF rejects any such request (`403`) unless the header matches the cookie
  (constant-time comparison).

An attacker's page can force the cookie to be sent automatically, but can't read the `/bff/me`
JSON response cross-origin (CORS blocks that) and so can't produce a matching header value.

`POST /bff/logout` is the one endpoint the SPA reaches with a top-level form submit (it has to be a
navigation to follow Keycloak's end-session redirects), so it also accepts the token as the
`csrfToken` form field, and checks it even when no session cookie arrives. Logout deletes the
`bff-csrf` cookie, so the next session gets a new token.

Only `POST`/`PUT`/`PATCH`/`DELETE` are checked. `SameSite=Lax` still sends the session cookie on a
cross-site top-level `GET`, so **backend `GET` endpoints must not change state**. That is the
backend's responsibility; the BFF doesn't try to guess which `GET`s are safe.

#### Session-bound tokens (`Csrf:BindToSession`)

The default double-submit cookie has two weaknesses:
- A sibling subdomain is the same *site*, so it can set a `bff-csrf` cookie for the parent domain
  with a value it knows.
- A cookie planted before login is reused for the session.

`Csrf:BindToSession=true` (default `false`) switches to a synchronizer token:
- The token is generated at sign-in and stored in the server-side session ticket
  (`AuthenticationProperties.Items`, encrypted in Redis). Every login gets a new one, and an org
  switch keeps it.
- Sessions created before the flag was turned on get a token on their next request.
- Authenticated requests are checked against the **session's** token. Cookies are ignored, so a
  planted one is useless.
- The cookie becomes `__Host-bff-csrf` outside Development (host-only, `Secure`, `Path=/`), so a
  subdomain can't set it. A leftover `bff-csrf` cookie is deleted. The cookie is still needed for
  one case: a logout form posted after the session already expired, which is checked by matching
  the cookie against the form field, as before.

The SPA side is unchanged: it still reads `csrfToken` from `/bff/me`. Right after the flag is turned
on, an SPA holding a token from before gets one `403` until it re-reads `/bff/me`.

### Proxied requests and responses

Cookies are never forwarded to the proxied API: YARP strips the `Cookie` header (the session cookie
is a BFF credential, not an API one) and replaces any client-sent `Authorization` header with the
session's access token. `X-Forwarded-*` are set by YARP. **Every other request header is forwarded
exactly as the client sent it**, so backends must trust only the Bearer token, never headers like
`X-User-Id` or `X-Roles`.

The backend's response headers reach the browser on the BFF's own origin. With
`ReverseProxy:RestrictResponseHeaders=true` (default `false`), the BFF strips these from proxied
responses:

| Header | Why |
|---|---|
| `Set-Cookie` | A backend could overwrite the BFF's session or CSRF cookie (session fixation). |
| `Access-Control-*` | The BFF owns CORS. A backend reflecting any origin would otherwise bypass `Cors:AllowedOrigins`. |
| `Clear-Site-Data` | A backend could wipe the BFF's cookies (forced logout). |
| `Server`, `X-Powered-By`, `X-AspNet-Version`, `X-AspNetMvc-Version` | Fingerprinting. |

Headers the BFF itself sets on the same response (its CORS headers, a fresh CSRF cookie, a renewed
session cookie) are kept. `ReverseProxy:AdditionalBlockedResponseHeaders` adds more names to strip;
a trailing `*` matches a prefix (`["X-Internal-*"]`).

### CORS

Only origins listed in `Cors:AllowedOrigins` (the SPA's own origin) are allowed, and
`AllowCredentials()` is required so the session cookie can flow on cross-port requests in local
dev (the SPA and BFF run on different ports).

Every listed origin can read `/bff/me` (claims and the CSRF token) and call the API as the user, so
each one must be exactly one trusted `https` origin. Outside Development, the BFF logs a warning for
each entry that:
- isn't an absolute `https` URL,
- has a path, query or trailing `/` (it would never match a browser's `Origin`),
- is `localhost` or a loopback address, or
- contains `*`.

`Cors:StrictOriginValidation=true` turns those warnings into a startup failure.

`Cors:AllowedMethods` and `Cors:AllowedHeaders` (empty = any, the default) narrow the policy, e.g.
`["GET","POST","PUT","DELETE"]` and `["Content-Type","X-CSRF-Token"]`.

### Security headers (CSP, clickjacking)

The BFF stops tokens from being stolen, but script running in the SPA (an XSS) can still call
`/bff/me` and `/api/**` with the user's session while the page is open. A Content Security Policy is
the main defense against that. These headers are **on by default** (`SecurityHeaders:Enabled`,
default `true`). The BFF adds them to every response that doesn't already carry them, including
the SPA's own files, in every environment:

| Key | Default | Header |
|---|---|---|
| `SecurityHeaders:Enabled` | `true` | master switch; `false` sends none of the headers below |
| `SecurityHeaders:ContentSecurityPolicy` | see below | `Content-Security-Policy` |
| `SecurityHeaders:ContentSecurityPolicyReportOnly` | `false` | sends the CSP as `Content-Security-Policy-Report-Only` instead |
| `SecurityHeaders:FrameOptions` | `DENY` | `X-Frame-Options` |
| `SecurityHeaders:ContentTypeOptions` | `nosniff` | `X-Content-Type-Options` |
| `SecurityHeaders:ReferrerPolicy` | `strict-origin-when-cross-origin` | `Referrer-Policy` |
| `SecurityHeaders:CrossOriginOpenerPolicy` | `same-origin` | `Cross-Origin-Opener-Policy` |
| `SecurityHeaders:PermissionsPolicy` | empty | `Permissions-Policy` |

An empty value means that header isn't sent. The default CSP is:

```
default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self';
connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self' {keycloak} {allowedOrigins}; frame-ancestors 'none'
```

- `{keycloak}` and `{allowedOrigins}` are replaced at startup with the origin of
  `Keycloak:auth-server-url` and the origins in `Cors:AllowedOrigins`. `form-action` needs them
  because Chrome applies it to every redirect after the logout form POST
  (`/bff/logout` → Keycloak → `redirectUri`).
- `style-src 'unsafe-inline'` is there because many SPA frameworks inject inline styles. Remove it
  if yours doesn't.
- Inline `<script>` blocks and scripts from CDNs are blocked. Put the extra sources in the policy,
  or roll out with `ContentSecurityPolicyReportOnly=true` (add a `report-uri`/`report-to` directive)
  and watch the browser console first.
- `frame-ancestors 'none'` and `X-Frame-Options: DENY` stop other sites from framing the app. To
  allow embedding, change `frame-ancestors` and set `FrameOptions` to empty.
- A proxied backend that sends its own `Content-Security-Policy` (e.g. Swagger UI under `/api`)
  keeps it.

**Overriding.** Every value can be replaced with config or environment variables, from smallest to
biggest change:

```yaml
environment:
  # Replace the policy (keep the placeholders if you use the logout form)
  SecurityHeaders__ContentSecurityPolicy: "default-src 'self'; script-src 'self' https://cdn.example.com; form-action 'self' {keycloak} {allowedOrigins}; frame-ancestors 'none'"
  # Report violations instead of blocking them while you tune the policy
  SecurityHeaders__ContentSecurityPolicyReportOnly: "true"
  # Drop a single header: set it to empty
  SecurityHeaders__FrameOptions: ""
  # Turn all of them off (logs a warning outside Development)
  SecurityHeaders__Enabled: "false"
```

**Upgrading:** an SPA served by the BFF now gets the CSP above. If it uses inline scripts, CDN
assets or calls to other origins, it can break until you adjust the policy. Use report-only mode
or opt out as shown.

### Running behind a reverse proxy (forwarded headers)

When a TLS-terminating proxy (Traefik, nginx, an ingress) sits in front of the BFF, the BFF only
sees plain HTTP from the proxy. Without help it would build OIDC redirect URIs and `Secure` cookies
from the wrong scheme/host, and YARP would tell downstream APIs the request was `http` (which makes
an API that calls `UseHttpsRedirection()` answer 307 - and the proxied browser follows that redirect
straight to the API, bypassing the BFF and its session).

`X-Forwarded-*` support is therefore **opt-in and off by default**. Trusting these headers from
arbitrary clients is a vulnerability, and this BFF is also meant to be exposed directly:

- `X-Forwarded-Host` spoofing changes the host the BFF sees, which feeds the OIDC `redirect_uri`
  and could steer a login flow to an attacker-controlled host.
- `X-Forwarded-Proto` spoofing makes a plain-HTTP request look secure (cookie flags, redirects).
- `X-Forwarded-For` spoofing defeats IP-based rate limiting, allowlists and audit logs.

Enable it only when a trusted proxy is in front (`ForwardedHeaders` section, or
`ForwardedHeaders__*` env vars):

| Key | Default | Meaning |
|---|---|---|
| `ForwardedHeaders:Enabled` | `false` | Master switch. When `false` the headers are ignored entirely. |
| `ForwardedHeaders:KnownProxies` | none | Proxy IP addresses whose headers are trusted. |
| `ForwardedHeaders:KnownNetworks` | none | CIDR ranges to trust, e.g. the Docker network subnet `172.18.0.0/16`. |
| `ForwardedHeaders:TrustHost` | `false` | Also honour `X-Forwarded-Host`. Only enable if the proxy sets it and you rely on it. |

If `Enabled` is `true` but no proxies or networks are listed, only loopback is trusted, so the
setting fails safe. Headers from any other address are ignored.

```yaml
# Behind Traefik on a private Docker network
environment:
  ForwardedHeaders__Enabled: "true"
  ForwardedHeaders__KnownNetworks__0: "172.18.0.0/16"
```

When enabled, `UseForwardedHeaders()` is the first middleware in the pipeline (see
`ForwardedHeadersExtensions.cs` and `Program.cs`), so everything after it - authentication, the
OIDC handler, CSRF, YARP - sees the original scheme and client IP. In a chain such as
browser -> Traefik -> BFF -> API, the BFF must have this enabled or it will forward
`X-Forwarded-Proto: http` to the API even though the browser used HTTPS.

Enforce HTTPS at the proxy edge (e.g. a Traefik entrypoint redirect) rather than in the internal
services. The BFF does not call `UseHttpsRedirection()`. Outside Development it does send
`Strict-Transport-Security` (`UseHsts()`, 30 days) on responses to HTTPS requests - behind a
TLS-terminating proxy that needs `ForwardedHeaders:Enabled`, or the proxy can add the header itself.

### Host filtering (`AllowedHosts`)

The OIDC `redirect_uri` is built from the request's `Host` header (or `X-Forwarded-Host` with
`TrustHost`). The default `AllowedHosts=*` accepts any host, leaving Keycloak's redirect URI check as
the only guard. In production set it to the BFF's public host name(s), `;`-separated:

```yaml
environment:
  AllowedHosts: "app.example.com"
```

Requests with any other `Host` get a `400`. The BFF logs a startup warning in Production while
`AllowedHosts` is still `*`.

### Production hardening flags

These protections can change how an existing deployment behaves, so each is **off by default**,
except `SecurityHeaders:Enabled` and `DataProtection:RequireKeyEncryption`, which are **on**.
Outside Development, every one left off (or misconfigured) logs a startup warning. The strict checks fail startup instead, outside
Development only. Turn them on once your SPA and backend are ready:

| Flag | What it does | Section |
|---|---|---|
| `SecurityHeaders:Enabled` (**on by default**) | CSP, `X-Frame-Options`, `nosniff`, `Referrer-Policy`, COOP | Security headers |
| `Csrf:BindToSession` | Session-bound CSRF token, `__Host-bff-csrf` cookie | CSRF protection |
| `ReverseProxy:RestrictResponseHeaders` | Strip backend `Set-Cookie`, `Access-Control-*`, `Clear-Site-Data`, fingerprinting headers | Proxied requests and responses |
| `Cors:StrictOriginValidation` | Startup fails on a non-https, localhost, wildcard or path-carrying origin | CORS |
| `Redis:RequireSecureConnection` | Startup fails unless the Redis connection has a password and `ssl=true` | Data Protection keys |
| `DataProtection:RequireKeyEncryption` (**on by default**) | Startup fails (with Redis) unless `DataProtection:CertificatePath` is set | Data Protection keys |

`samples/custom-config-override/appsettings.Production.json` shows a config with the first four
turned on.

### Optionally serving the SPA from the same origin

`Program.cs` unconditionally wires up `UseStaticFiles()` and a custom `MapSpaFallback()` endpoint
for any request that doesn't match `/bff/*`, `/api/**`, or another mapped endpoint. This
repo ships no `wwwroot` of its own, so it's a true no-op on the base image: unmatched routes 404
as normal, and proxy-only deployments are completely unaffected.

`/bff/*`, `/api/**`, and Aspire's `/health`/`/alive` checks are reserved prefixes: static-file
serving is explicitly excluded from them (`UseWhen` around `UseStaticFiles()` in `Program.cs`), so
those routes always reach their real handler even if a downstream image's `wwwroot` happens to
contain a file or folder with a colliding name (e.g. an accidentally-named `wwwroot/api/`).

To co-locate a SPA build with the BFF in one container, build a downstream image
`FROM ghcr.io/veniaminbalan/bff.proxy:v1.0.0` that copies the SPA's build output into `./wwwroot`. Once its
`index.html` is present, unmatched routes serve that file instead of 404ing - giving you a
same-origin deployment (one container, no extra network hop) while keeping `BFF.Proxy` itself
generic. CORS and the CSRF `/bff/me` token round-trip (below) remain fully configurable either
way, since the same image also has to support the SPA being hosted on a different origin
entirely.

See [`samples/`](samples) for worked examples of building on top of the base image: embedding a
pre-built or from-source SPA, running it as a pure proxy with a split-origin SPA, and baking
per-environment config into a downstream image.

#### Mounting more than one SPA

A downstream image isn't limited to one app: any immediate subdirectory of `wwwroot` that has its
own `index.html` is auto-mounted at `/<subdirectory-name>/...` with its own client-side-routing
fallback, discovered at startup - no config or environment variables needed on either side. Copy a
second build into `wwwroot/admin/` (alongside or instead of overwriting the top-level `wwwroot`)
and it's reachable at `/admin/...`, independently of whatever's served from `/`. See
[`samples/multi-spa/`](samples/multi-spa) for a worked example.

The one thing this can't fix automatically: each mounted SPA's own build has to be configured
with a matching base path (e.g. Vite's `base: '/admin/'`) so its bundled asset URLs resolve under
`/admin/...` instead of assuming it owns the root - that's a frontend-build setting, not something
the BFF can correct at runtime.

### Keycloak configuration

Keycloak settings are required, strongly-typed configuration (`KeycloakOptions.cs`), bound from a
`Keycloak` section shape (`realm`, `auth-server-url`, `resource`, `credentials.secret`) rather
than a single ad hoc `Authority` string. Binding is validated at startup (`ValidateOnStart()`), so
a missing value fails fast instead of silently falling back to a hardcoded realm/host. The
realm-scoped issuer URL (`Authority`) is computed once (`{auth-server-url}/realms/{realm}`) and
reused everywhere - the `KeycloakClient` HttpClient, the OIDC handler, token refresh, and the
Keycloak health check.

#### Do not request `offline_access`

The BFF requests `openid profile` only, on purpose. Since **Keycloak 26.1.0**, Keycloak removes the
initial online session when `offline_access` is requested as the first interaction for that
session (upgrade guide, quoted in
[keycloak#36717](https://github.com/keycloak/keycloak/issues/36717): "Keycloak removes the initial
online session if the offline_scope is directly requested as the first interaction for the
session"; see also [#36921](https://github.com/keycloak/keycloak/issues/36921) and
[#36499](https://github.com/keycloak/keycloak/discussions/36499)). A BFF login with
`offline_access` therefore ends up with only an *offline* session and no SSO session:

- no lasting `KEYCLOAK_IDENTITY` cookie, so other apps and the account console ask you to log in again;
- silent login (`prompt=none`) fails with `login_required`;
- logout shows "Session not active" (the `id_token_hint`'s `sid` no longer exists);
- back-channel logout never reaches the other clients, because there is no shared user session.

It can look intermittent: if the user already had an online session (e.g. from logging into the
account console first), the request is not the first interaction and SSO works. A test that only
starts the login and never redeems the code will not reproduce it.

Keycloak issues an online refresh token without `offline_access`, and that is what the proactive
refresh uses. The consequence is that BFF sessions end with the SSO session
(`ssoSessionIdleTimeout` / `ssoSessionMaxLifespan`); raise those in the realm if you need longer
sessions. If you ever do need offline tokens, establish the online session first and request
`offline_access` in a separate, second authorization request.

## Setup

Running the BFF requires three things reachable: a Keycloak realm with a confidential client set
up for it, a Redis instance, and the downstream API it proxies to. All of this is plain
configuration - nothing here is specific to any particular orchestration/hosting setup.

### 1. Keycloak client

Create a confidential client in the target realm (Admin Console -> Clients -> Create client):

| Setting | Value | Why |
|---|---|---|
| Client authentication | On (confidential) | The BFF needs a secret to exchange the auth code server-side; a public client can't do this safely. |
| Standard flow (Authorization Code) | On | This is the flow the BFF's OIDC handler uses. |
| Valid redirect URIs | `https://<bff-host>/*` (and the SPA's own origin if it redirects through post-login) | Where Keycloak is allowed to send the browser back to after login. |
| Web origins | `https://<bff-host>` | CORS allowance for the BFF's own calls into Keycloak. |
| Backchannel logout URL | `https://<bff-host>/bff/logout/backchannel` | Without this, Keycloak never calls `/bff/logout/backchannel`, so a logout in another app won't kill this BFF's session for the same user. This has to be set explicitly - Keycloak does not infer it. |

After saving, open the Credentials tab and copy the client secret - you'll need it below.

If the same client is also used by a resource API for its own service-to-service Keycloak calls
(a common shortcut - see "One client, two roles reused deliberately" below), also enable "Service
accounts roles" on it; the BFF itself doesn't need that setting.

### 2. Redis (optional)

Any reachable Redis instance works - this is where session tickets (tokens + claims) are stored,
keyed by the session cookie's opaque id. For local development, a throwaway container is enough:

```bash
docker run --rm -p 6379:6379 redis:7
```

Redis is optional: if `ConnectionStrings:Redis` is left unset, the BFF falls back to an
in-process in-memory cache automatically, so you can run it standalone without Docker. This
fallback is for local dev / single-instance use only - it does not share session state across
instances, and back-channel logout only removes the session from the instance that handled the
logout callback. Anything that needs to run more than one BFF instance, or rely on back-channel
logout working regardless of which instance a user's session lives on, should configure Redis.

In production, use a Redis with a password and TLS (see "Data Protection keys" and
`Redis:RequireSecureConnection`).

### 3. Configuration

Fill in `BFF.Proxy/appsettings.json` (or an environment-specific
`appsettings.<Environment>.json`, or environment variables using the standard ASP.NET Core
`Section__Key` convention):

```json
{
  "ConnectionStrings": {
    "Redis": "localhost:6379,abortConnect=false"
  },
  "Keycloak": {
    "realm": "<your realm>",
    "auth-server-url": "http://localhost:7080",
    "resource": "<the client id you created above>",
    "credentials": {
      "secret": "<the client secret you copied above>"
    }
  },
  "Cors": {
    "AllowedOrigins": ["https://<spa-origin>"]
  },
  "ReverseProxy": {
    "BackendAddress": "http://localhost:6081"
  }
}
```

`ConnectionStrings:Redis` can be omitted entirely - the BFF then uses the in-memory cache
fallback described above.

All four `Keycloak:*` values are required - `KeycloakOptions` binds them at startup with
`ValidateOnStart()`, so a missing value fails immediately with a clear error instead of the app
starting and failing mysteriously on first login attempt. `ReverseProxy:BackendAddress` points at
whichever resource server the BFF is proxying `/api/**` to. The route's path match and
`AuthorizationPolicy` are fixed in code (`BffServiceCollectionExtensions.cs`), not configurable -
only the destination address is.

### 4. Run it

```bash
cd BFF.Proxy
dotnet run
```

The SPA needs to know where the BFF ended up listening (its own base URL, used for `/bff/*` calls
and as the proxy target for `/api/*` calls) - see [BFF_CLIENT_SETUP.md](BFF_CLIENT_SETUP.md) for
how to wire a React SPA up to it.

By default `dotnet run` uses the `Development` launch profile, which layers
`appsettings.Development.json` on top of `appsettings.json` (see `Properties/launchSettings.json`).
Use that file for local overrides (e.g. `Cors:AllowedOrigins` pointing at your SPA's dev server)
instead of editing `appsettings.json`.

## Running with Docker

### Build the image

```bash
docker build -t bff-proxy -f BFF.Proxy/Dockerfile .
```

### Run it

```bash
docker run --rm -p 8080:8080 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e ConnectionStrings__Redis=host.docker.internal:6379,abortConnect=false \
  -e Keycloak__realm=<your realm> \
  -e Keycloak__auth-server-url=http://host.docker.internal:7080 \
  -e Keycloak__resource=<your client id> \
  -e Keycloak__credentials__secret=<your client secret> \
  -e Cors__AllowedOrigins__0=http://localhost:3000 \
  -e ReverseProxy__BackendAddress=http://host.docker.internal:6081 \
  bff-proxy
```

Configuration is supplied the same way as any ASP.NET Core app: environment variables using the
`Section__Key` convention (double underscore for nesting), which override whatever is baked into
`appsettings.json`. There's no separate Docker-specific configuration mechanism.

### `ASPNETCORE_ENVIRONMENT`

The image defaults to `ASPNETCORE_ENVIRONMENT=Production`. Set it to `Development` (as above) when
running the container for local development against `localhost` dependencies - this makes the app
pick up `appsettings.Development.json` in addition to environment variable overrides. Whenever the
app isn't running as `Production` it logs a startup warning, since a non-Production configuration
is not secure and must never be used outside local development.

Pre-built images are published to `ghcr.io` on every `v*.*.*` tag push (see
`.github/workflows/docker-publish.yml`):

```bash
docker pull ghcr.io/veniaminbalan/bff.proxy:v1.0.0
```

### Docker Compose (dev setup)

`docker-compose.yml` at the repo root spins up the BFF alongside a Redis container, wired for
local development (`ASPNETCORE_ENVIRONMENT=Development`). It still needs a reachable Keycloak
instance and resource API - point at wherever those are already running (e.g. `localhost` via
`host.docker.internal`, or another compose project on the same Docker network).

```bash
cp .env.example .env   # fill in your Keycloak realm/client and backend API URL
docker compose up --build
```

The BFF listens on `http://localhost:8080`. Redis is deliberately not published on the host (it holds
every session ticket and has no password); use `docker compose exec redis redis-cli` to inspect it. See
`.env.example` for the full list of variables the compose file expects.

## Tests

`BFF.Proxy.Tests` (NUnit) has three layers, selectable by category:

| Category | What it runs | Needs |
|---|---|---|
| `Unit` | Redirect validation, CSRF comparison, `RedisTicketStore` encryption and sid index, CSP placeholder resolution, blocked-response-header matching, startup checks (CORS origins, Redis connection string) | nothing |
| `Integration` | The real app in-process (`WebApplicationFactory`) against a fake Keycloak and backend (WireMock): login/logout, CSRF (double-submit and session-bound), proxy transforms and response-header restriction, security headers, token refresh, back-channel logout with forged tokens, org switching, Production cookie/HSTS/host rules, strict startup checks, and every `samples/` layout (same-origin SPA, multi-SPA mounts, split-origin CORS, baked-in `appsettings.Production.json`) built from the samples' real files | nothing |
| `Keycloak` | End to end against a real Phase Two Keycloak (Testcontainers, realm from `BFF.Proxy.Tests/Keycloak/bff-test-realm.json`): browserless login, refresh, silent SSO, RP and back-channel logout, organizations | Docker |

```bash
dotnet test BFF.Proxy.slnx                                   # everything (CI does this)
dotnet test BFF.Proxy.slnx --filter "TestCategory!=Keycloak" # no Docker
```

No HTTPS is involved: the BFF runs in `Development` (HTTP metadata allowed) and the test realm has
`sslRequired: none`. The BFF listens on a real port and Testcontainers exposes it to Keycloak as
`host.testcontainers.internal`, so back-channel logout is tested for real.

To run the `Keycloak` tests against an existing realm instead of a container, set
`BFF_TEST_KEYCLOAK_URL`, `BFF_TEST_KEYCLOAK_REALM`, `BFF_TEST_KEYCLOAK_CLIENT_ID`,
`BFF_TEST_KEYCLOAK_CLIENT_SECRET`, `BFF_TEST_KEYCLOAK_USERNAME` and `BFF_TEST_KEYCLOAK_PASSWORD`. The
client must allow `http://localhost:5199/*` as redirect URI (port via `BFF_TEST_BFF_PORT`). Use a dedicated
test realm and user. Tests that need the admin API or the container's known orgs are skipped.

## Troubleshooting

| Symptom | Likely cause | Fix |
|---|---|---|
| Logging in through the BFF does not create `KEYCLOAK_IDENTITY`; SSO to other apps / account console fails; silent login returns `login_required`; "Session not active" on logout | `offline_access` requested on a first login (Keycloak >= 26.1.0) | Do not request it - see "Do not request `offline_access`". |
| A second BFF on the same host shows the user as logged in with the wrong tokens / no `org` claim | Cookie name, Redis prefix or Data Protection keys shared between instances | Fixed by per-client scoping (see Session storage). Clear old `bff-session` cookies once. |
| Back-channel logout returns 400 | (a) `events` claim checked against the wrong URI; the OIDC event is `http://schemas.openid.net/event/backchannel-logout` (no hyphen in `backchannel`). (b) JWKS fetch throws because `RequireHttps` was derived from the inbound request instead of the authority scheme | Both fixed in `BackchannelLogoutEndpoint.cs`, which now validates against the OIDC handler's cached Keycloak metadata (`RequireHttpsMetadata`: off only in Development). Check the `Bff.Proxy.BackchannelLogout` log lines. |
| Back-channel logout is never received | Client has no `Backchannel logout URL`, or Keycloak cannot reach the BFF (`host.docker.internal` in dev) | Set the URL on **every** BFF client, not only the first one. |
| Behind a reverse proxy, OIDC redirects use `http://` or the wrong host; `Secure` cookies are not set | Forwarded headers not enabled, or the proxy's IP/network is not in `KnownProxies`/`KnownNetworks` (headers from untrusted sources are silently ignored) | Set `ForwardedHeaders:Enabled=true` and list the proxy - see "Running behind a reverse proxy". |
| Browser request to `/api/...` gets a 307 to the API's own `https://` address, then 401 | The API redirects to HTTPS because the BFF forwarded `X-Forwarded-Proto: http` (or the API has no forwarded-headers support) | Enable forwarded headers on the BFF and the API, or enforce HTTPS at the proxy edge and drop `UseHttpsRedirection()` from the API. |
| Silent login falls back to the login button | `login_required` = no SSO session (see the first row); the reason is logged as `Bff.Proxy.OidcRemoteFailure` | Read the logged `error`; do not assume the org picker is at fault. |
| After upgrading, the SPA served by the BFF is blank or the console shows "Refused to execute/load …" | The default CSP (security headers are on by default) blocks inline scripts, CDN scripts/fonts, or calls to another origin | Move inline scripts into files, or add the sources to `SecurityHeaders:ContentSecurityPolicy`. Use `ContentSecurityPolicyReportOnly=true` to find every violation first; `SecurityHeaders:Enabled=false` opts out. |
| Logout form does nothing / console shows a `form-action` violation | A logout `redirectUri` origin (or Keycloak) is missing from `form-action` | Keep `{keycloak} {allowedOrigins}` in the policy, and list the SPA origin in `Cors:AllowedOrigins`. |
| `403 Missing or invalid CSRF token` right after turning on `Csrf:BindToSession` | The SPA still holds the token from before | The SPA re-reads `csrfToken` from `/bff/me` (on load, or on a `403`). |
| Startup fails with "`Cors:StrictOriginValidation` is on, but …" / "`Redis:RequireSecureConnection` is on, but …" | A strict hardening flag found a weak setting | Fix the named setting, or turn the flag off. Development is never checked. |
| After upgrading, startup fails with "`DataProtection:RequireKeyEncryption` is on, but …" | Redis is used without a Data Protection certificate; this check is on by default | Set `DataProtection:CertificatePath` (+ password) to a PFX, or opt out with `DataProtection:RequireKeyEncryption=false`. See "Data Protection keys". |

Note: with .NET 9+ the OIDC handler automatically uses Pushed Authorization Requests when the
provider advertises a PAR endpoint (the auth redirect then carries only `request_uri=`). That is
expected and was ruled out as the cause of the SSO problem above; it can be turned off with
`options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable` if a provider needs it.

## Why this shape (design rationale)

- **One client, two roles reused deliberately** - the same Keycloak client can be used both for
  the BFF's browser login (confidential, authorization code flow) and for a resource API's own
  service-account calls into Keycloak's Phase Two API. This trades some separation-of-concerns
  purity for one fewer client to manage; splitting into a dedicated client for the BFF is a
  reasonable follow-up if the two start needing different lifecycles (e.g. secret rotation).
- **Redis over in-memory session state by default** - needed for horizontal scaling and for
  back-channel logout to have somewhere durable to look up a session by Keycloak's `sid`. The
  in-memory fallback (used automatically when `ConnectionStrings:Redis` is unset) trades that away
  for zero-dependency local dev / single-instance runs.
- **YARP over a hand-rolled proxy** - request/response streaming, header handling, and health
  checks come for free; the only custom behavior needed is the one request transform that
  attaches the Bearer token.
- **Extension-method organization** - service registration (`BffServiceCollectionExtensions.cs`),
  CSRF middleware (`Csrf/`), and each endpoint (`Endpoints/`) are split into their own files so
  `Program.cs` stays a short, readable list of "what's wired up," not "how it's implemented."
