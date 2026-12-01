using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Bff.Proxy.Csrf;
using Bff.Proxy.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using StackExchange.Redis;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace Bff.Proxy;

public enum SessionCacheMode
{
    Redis,
    InMemory
}

public static class BffServiceCollectionExtensions
{
    public static async Task<SessionCacheMode> AddBffServicesAsync(this WebApplicationBuilder builder)
    {
        // Required - startup fails if realm/auth-server-url/resource/credentials.secret are missing from config,
        // instead of silently falling back to a hardcoded realm. appsettings.json ships them as empty strings,
        // which binding accepts, so empty counts as missing.
        builder.Services.AddOptions<KeycloakOptions>()
            .Bind(builder.Configuration.GetSection(KeycloakOptions.SectionName))
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.Realm)
                     && !string.IsNullOrWhiteSpace(o.AuthServerUrl)
                     && !string.IsNullOrWhiteSpace(o.Resource)
                     && !string.IsNullOrWhiteSpace(o.Credentials?.Secret),
                "Keycloak:realm, Keycloak:auth-server-url, Keycloak:resource and Keycloak:credentials:secret must be configured.")
            .ValidateOnStart();

        // Several BFF instances (one per SPA) can share a browser host, Redis and a machine's
        // Data Protection key ring. Scope each instance's session state by its Keycloak client so one
        // instance never accepts a session (and tokens) issued to another - cookies are not port-scoped,
        // so on localhost the instances would otherwise read each other's cookie.
        var instanceId = builder.Configuration[$"{KeycloakOptions.SectionName}:resource"];
        if (string.IsNullOrWhiteSpace(instanceId))
            throw new InvalidOperationException("Keycloak:resource must be configured.");

        // Before ConnectionMultiplexer.ConnectAsync below, so an insecure Redis connection is refused, not opened.
        SecurityStartupChecks.ThrowIfStrictChecksFail(builder.Configuration, builder.Environment);

        builder.Services.AddOptions<SecurityHeadersOptions>()
            .Bind(builder.Configuration.GetSection(SecurityHeadersOptions.SectionName));
        builder.Services.AddOptions<CsrfOptions>()
            .Bind(builder.Configuration.GetSection(CsrfOptions.SectionName));
        var bindCsrfToSession = builder.Configuration.GetValue<bool>($"{CsrfOptions.SectionName}:BindToSession");

        var dataProtection = builder.Services.AddDataProtection().SetApplicationName($"Bff.Proxy:{instanceId}");

        var redisConnectionString = builder.Configuration.GetConnectionString("Redis");
        var cacheMode = string.IsNullOrWhiteSpace(redisConnectionString)
            ? SessionCacheMode.InMemory
            : SessionCacheMode.Redis;

        // Register an HttpClient tailored for Phase Two / Keycloak REST calls. BaseAddress is the
        // realm-scoped authority with a trailing slash, so callers can use realm-relative paths
        // like "orgs" or "users/switch-organization" without hardcoding the realm name.
        builder.Services.AddHttpClient("KeycloakClient", (sp, client) =>
        {
            var keycloakOptions = sp.GetRequiredService<IOptions<KeycloakOptions>>().Value;
            client.BaseAddress = new Uri($"{keycloakOptions.Authority}/");
        });

        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        var allowedMethods = builder.Configuration.GetSection("Cors:AllowedMethods").Get<string[]>() ?? [];
        var allowedHeaders = builder.Configuration.GetSection("Cors:AllowedHeaders").Get<string[]>() ?? [];
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("BffClient", policy =>
            {
                policy.WithOrigins(allowedOrigins).AllowCredentials();

                // Empty = any, which is what every existing deployment relies on; set them to narrow the policy.
                if (allowedMethods.Length > 0)
                    policy.WithMethods(allowedMethods);
                else
                    policy.AllowAnyMethod();

                if (allowedHeaders.Length > 0)
                    policy.WithHeaders(allowedHeaders);
                else
                    policy.AllowAnyHeader();
            });
        });

        builder.Services.AddHttpClient("KeycloakHealthClient", client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddHttpClient("ProxiedBackendHealthClient", client => client.Timeout = TimeSpan.FromSeconds(5));

        var healthChecksBuilder = builder.Services.AddHealthChecks()
            .AddCheck<KeycloakHealthCheck>("keycloak", tags: ["ready"])
            .AddCheck<ProxiedBackendHealthCheck>("proxied-backend", tags: ["ready"]);

        if (cacheMode == SessionCacheMode.Redis)
        {
            var redisConnectionMultiplexer = await ConnectionMultiplexer.ConnectAsync(redisConnectionString!);
            builder.Services.AddSingleton<IConnectionMultiplexer>(redisConnectionMultiplexer);

            builder.Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddRedisInstrumentation(redisConnectionMultiplexer));

            healthChecksBuilder.AddRedis(redisConnectionString!, name: "redis", tags: ["ready"]);

            builder.Services.AddStackExchangeRedisCache(options =>
            {
                options.ConnectionMultiplexerFactory = () => Task.FromResult<IConnectionMultiplexer>(redisConnectionMultiplexer);
                options.InstanceName = $"BffSessionCache:{instanceId}:";
            });

            // Share the key ring across instances (and keep it across restarts) unless a file path is configured.
            if (string.IsNullOrWhiteSpace(builder.Configuration["DataProtection:KeysPath"]))
            {
                dataProtection.PersistKeysToStackExchangeRedis(
                    redisConnectionMultiplexer, $"BffDataProtection-Keys:{instanceId}");
            }
        }
        else
        {
            // No ConnectionStrings:Redis configured - fall back to an in-process cache.
            // Suitable for local dev / single-instance use only: session state is not shared
            // across instances, and back-channel logout only affects the local instance's sessions.
            builder.Services.AddDistributedMemoryCache();
        }

        ConfigureDataProtectionKeys(builder, dataProtection);

        builder.Services.AddSingleton<RedirectUriValidator>();
        builder.Services.AddSingleton<SigningKeyRefresher>();
        builder.Services.AddSingleton<CachedHealthReport>();

        builder.Services.AddSingleton<RedisTicketStore>();
        builder.Services.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<RedisTicketStore>());
        builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<ITicketStore>((options, ticketStore) => options.SessionStore = ticketStore);

        builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<IHttpClientFactory, IOptions<KeycloakOptions>>((options, httpClientFactory, keycloakOptions) =>
            {
                if (bindCsrfToSession)
                {
                    // A new login arrives with fresh properties, so it always gets a new token. The org switch
                    // re-signs in with the session's own properties and keeps the token the SPA already holds.
                    options.Events.OnSigningIn = context =>
                    {
                        context.Properties.Items.TryAdd(CsrfConstants.SessionItemKey, CsrfConstants.NewToken());
                        return Task.CompletedTask;
                    };
                }

                options.Events.OnValidatePrincipal = async context =>
                {
                    // First, and on every request: the refresh step below returns early in most cases.
                    if (bindCsrfToSession)
                        EnsureSessionCsrfToken(context);

                    await RefreshAccessTokenIfExpiringAsync(context, httpClientFactory, keycloakOptions.Value);
                };
            });

        builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                options.Cookie.Name = builder.Environment.IsDevelopment()
                    ? $"bff-session-{System.Text.RegularExpressions.Regex.Replace(instanceId, "[^A-Za-z0-9_-]", "_")}"
                    : "__Host-bff-session"; // Secure prefix; host-scoped, so already unique per instance
                options.Cookie.HttpOnly = true;             // Prevents XSS access
                options.Cookie.SameSite = SameSiteMode.Lax; // Adjust to Strict if on identical domain
                options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
            })
            .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                var keycloakOptions = builder.Configuration.GetSection(KeycloakOptions.SectionName).Get<KeycloakOptions>()!;
                options.Authority = keycloakOptions.Authority;
                options.ClientId = keycloakOptions.Resource;
                options.ClientSecret = keycloakOptions.Credentials.Secret;
                options.ResponseType = "code";
                options.SaveTokens = true; // Saves access_token and refresh_token into Redis TicketStore
                options.GetClaimsFromUserInfoEndpoint = true;
                options.RequireHttpsMetadata = !builder.Environment.IsDevelopment(); // For local dev with HTTP
                // Enforce HTTPS in production
                // Set to true in production with HTTPS
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                // Deliberately NOT requesting offline_access. Since Keycloak 26.1.0 the initial online session is removed
                // when offline_access is requested as the first interaction, leaving no SSO session (no KEYCLOAK_IDENTITY,
                // silent login = login_required, no SSO across apps, no backchannel logout). Keycloak issues an online
                // refresh token without it, which is what OnValidatePrincipal uses. See README "Do not request offline_access".

                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    if (context.Properties.Items.TryGetValue("prompt", out var prompt) && !string.IsNullOrWhiteSpace(prompt))
                    {
                        context.ProtocolMessage.SetParameter("prompt", prompt);
                    }

                    return Task.CompletedTask;
                };

                // A silent SSO check (prompt=none) fails with login_required/interaction_required when
                // there's no active Keycloak session. Don't surface that as an error page - just send the
                // browser back to the SPA so it can fall back to showing an explicit login button.
                options.Events.OnRemoteFailure = context =>
                {
                    var isSilentAttempt = context.Properties?.Items.TryGetValue("prompt", out var prompt) == true
                                          && prompt == "none";

                    // Failure.Message carries Keycloak's error / error_description (e.g. interaction_required
                    // when a required step like the org picker can't run under prompt=none). Log it before
                    // the silent case swallows it, otherwise there is no trace of why SSO fell back to login.
                    // login_required on a silent attempt is the normal "no SSO session" outcome, so it is not a warning.
                    var failureLogger = context.HttpContext.RequestServices
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Bff.Proxy.OidcRemoteFailure");
                    if (isSilentAttempt)
                    {
                        failureLogger.LogInformation(
                            "Silent OIDC attempt failed (client={Client}): {Message}",
                            options.ClientId, context.Failure?.Message);
                    }
                    else
                    {
                        failureLogger.LogWarning(context.Failure,
                            "OIDC remote failure (client={Client}): {Message}",
                            options.ClientId, context.Failure?.Message);
                    }

                    if (isSilentAttempt)
                    {
                        context.HandleResponse();
                        var redirectValidator = context.HttpContext.RequestServices.GetRequiredService<RedirectUriValidator>();
                        context.Response.Redirect(redirectValidator.Sanitize(context.HttpContext, context.Properties?.RedirectUri));
                    }

                    return Task.CompletedTask;
                };
            });

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("RequireAuthenticatedUser", policy => policy.RequireAuthenticatedUser());
        });

        // Route shape (path match, cluster, auth policy) is fixed application behavior, not
        // environment config - only the backend address legitimately varies per environment.
        // Defining it in code keeps a stray env var / appsettings override from silently
        // dropping the AuthorizationPolicy or mangling the path match.
        var backendAddress = builder.Configuration["ReverseProxy:BackendAddress"];
        if (string.IsNullOrWhiteSpace(backendAddress))
            throw new InvalidOperationException("ReverseProxy:BackendAddress must be configured.");

        var routes = new[]
        {
            new RouteConfig
            {
                RouteId = "backend-apis",
                ClusterId = "dotnet-backend-cluster",
                AuthorizationPolicy = "RequireAuthenticatedUser",
                Match = new RouteMatch { Path = "/api/{**catch-all}" }
            }
        };

        var clusters = new[]
        {
            new ClusterConfig
            {
                ClusterId = "dotnet-backend-cluster",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["backend1"] = new DestinationConfig { Address = backendAddress }
                }
            }
        };

        // Backend response headers are passed to the browser as-is unless this is on (opt-in: a backend might rely on
        // setting its own cookies today).
        var blockedResponseHeaders = builder.Configuration.GetValue<bool>("ReverseProxy:RestrictResponseHeaders")
            ? new BlockedResponseHeaders(
                builder.Configuration.GetSection("ReverseProxy:AdditionalBlockedResponseHeaders").Get<string[]>())
            : null;

        builder.Services.AddReverseProxy()
            .LoadFromMemory(routes, clusters)
            .AddTransforms(builderContext =>
            {
                // The browser's cookies (the BFF session cookie above all, plus the CSRF and OIDC correlation
                // cookies) are credentials for the BFF, not for the API. Don't hand them to the backend, where
                // any request logging or a compromised service could replay the session against the BFF.
                builderContext.AddRequestHeaderRemove("Cookie");

                // Intercept every proxied request and attach the Bearer token from the session. Never let a
                // client-supplied Authorization header through in its place.
                builderContext.AddRequestTransform(async transformContext =>
                {
                    var accessToken = await transformContext.HttpContext.GetTokenAsync("access_token");
                    transformContext.ProxyRequest.Headers.Authorization = string.IsNullOrEmpty(accessToken)
                        ? null
                        : new AuthenticationHeaderValue("Bearer", accessToken);
                });

                if (blockedResponseHeaders is not null)
                    builderContext.AddResponseHeaderRestriction(blockedResponseHeaders);
            });

        return cacheMode;
    }

    // Sessions created before Csrf:BindToSession was switched on have no token yet. Add one and renew, so the ticket
    // is stored with it and every later request sees the same value.
    private static void EnsureSessionCsrfToken(CookieValidatePrincipalContext context)
    {
        if (context.Properties.Items.TryAdd(CsrfConstants.SessionItemKey, CsrfConstants.NewToken()))
            context.ShouldRenew = true;
    }

    // Proactively refresh the access token on every request once it's within 60s of expiry,
    // instead of letting it expire and forwarding a stale Bearer token to the backend.
    private static async Task RefreshAccessTokenIfExpiringAsync(
        CookieValidatePrincipalContext context, IHttpClientFactory httpClientFactory, KeycloakOptions keycloakOptions)
    {
        var expiresAtValue = context.Properties.GetTokenValue("expires_at");
        if (string.IsNullOrEmpty(expiresAtValue))
            return;

        if (!DateTimeOffset.TryParse(
                expiresAtValue,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var expiresAt))
            return;

        if (expiresAt - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(60))
            return; // still valid, nothing to do

        var refreshToken = context.Properties.GetTokenValue("refresh_token");
        if (string.IsNullOrEmpty(refreshToken))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var tokenEndpoint = $"{keycloakOptions.Authority}/protocol/openid-connect/token";
        var client = httpClientFactory.CreateClient("KeycloakClient");

        var tokenParams = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = keycloakOptions.Resource,
            ["client_secret"] = keycloakOptions.Credentials.Secret,
            ["refresh_token"] = refreshToken
        };

        // Note: concurrent requests arriving while the token is near expiry can each
        // trigger a refresh; Keycloak tolerates this unless refresh token rotation is
        // configured to be strictly single-use.
        var response = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(tokenParams));
        if (!response.IsSuccessStatusCode)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var newAccessToken = root.GetProperty("access_token").GetString()!;
        var newRefreshToken = root.TryGetProperty("refresh_token", out var refreshTokenElement)
            ? refreshTokenElement.GetString()
            : refreshToken;
        var expiresIn = root.TryGetProperty("expires_in", out var expiresInElement)
            ? expiresInElement.GetInt32()
            : 300;

        context.Properties.UpdateTokenValue("access_token", newAccessToken);
        context.Properties.UpdateTokenValue("refresh_token", newRefreshToken ?? refreshToken);
        context.Properties.UpdateTokenValue(
            "expires_at",
            DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("o", CultureInfo.InvariantCulture));

        context.ShouldRenew = true;
    }

    // Where the Data Protection key ring lives and how it is protected at rest. The keys decrypt the session
    // cookie, the OIDC state and the session tickets stored in Redis, so:
    //  - DataProtection:KeysPath (a shared volume) keeps them out of Redis entirely; otherwise, in Redis mode,
    //    they are stored in Redis (above) so every instance can read every cookie;
    //  - DataProtection:CertificatePath (+ CertificatePassword), a PFX, encrypts them at rest. Without it,
    //    whoever can read the key store can decrypt the tickets (Program.cs warns about this in Production).
    private static void ConfigureDataProtectionKeys(WebApplicationBuilder builder, IDataProtectionBuilder dataProtection)
    {
        var keysPath = builder.Configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(keysPath))
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        }

        var certificatePath = builder.Configuration["DataProtection:CertificatePath"];
        if (!string.IsNullOrWhiteSpace(certificatePath))
        {
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath, builder.Configuration["DataProtection:CertificatePassword"]);
            dataProtection.ProtectKeysWithCertificate(certificate);
        }
    }
}
