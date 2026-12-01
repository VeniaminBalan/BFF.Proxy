using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Bff.Proxy;

// "SecurityHeaders" config section. On by default (the CSP is the main limit on what an XSS in the SPA can do with
// the session); Enabled=false opts out entirely, and an empty value means "don't send that header".
public sealed class SecurityHeadersOptions
{
    public const string SectionName = "SecurityHeaders";

    // style-src 'unsafe-inline' is a deliberate compromise: many SPA frameworks inject inline styles. Inline
    // scripts stay blocked, which is what limits an XSS. form-action lists Keycloak and the SPA origins because
    // Chrome applies it to every hop of the logout form's redirect chain (/bff/logout -> end-session -> SPA).
    public const string DefaultContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; " +
        "form-action 'self' {keycloak} {allowedOrigins}; frame-ancestors 'none'";

    public bool Enabled { get; set; } = true;
    public string? ContentSecurityPolicy { get; set; } = DefaultContentSecurityPolicy;
    public bool ContentSecurityPolicyReportOnly { get; set; }
    public string? FrameOptions { get; set; } = "DENY";
    public string? ContentTypeOptions { get; set; } = "nosniff";
    public string? ReferrerPolicy { get; set; } = "strict-origin-when-cross-origin";
    public string? CrossOriginOpenerPolicy { get; set; } = "same-origin";
    public string? PermissionsPolicy { get; set; } = "";
}

// Adds the configured headers to every response that doesn't already carry them. "Only if absent" lets a proxied
// backend that ships its own policy (e.g. Swagger UI under /api) keep it, while the SPA files, the fallback page
// and /bff/* always get the BFF's.
public sealed partial class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly KeyValuePair<string, string>[] _headers;
    private readonly Func<object, Task> _applyHeaders;

    public SecurityHeadersMiddleware(
        RequestDelegate next,
        IOptions<SecurityHeadersOptions> options,
        IOptions<KeycloakOptions> keycloakOptions,
        IConfiguration configuration)
    {
        _next = next;
        _headers = BuildHeaders(
            options.Value,
            keycloakOptions.Value.AuthServerUrl,
            configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? []);
        _applyHeaders = ApplyHeaders;
    }

    public Task InvokeAsync(HttpContext context)
    {
        // OnStarting, not now: YARP copies the backend's headers later, and those must win.
        context.Response.OnStarting(_applyHeaders, context);
        return _next(context);
    }

    private Task ApplyHeaders(object state)
    {
        var headers = ((HttpContext)state).Response.Headers;
        foreach (var (name, value) in _headers)
        {
            if (!headers.ContainsKey(name))
                headers[name] = value;
        }

        return Task.CompletedTask;
    }

    public static KeyValuePair<string, string>[] BuildHeaders(
        SecurityHeadersOptions options, string? keycloakAuthServerUrl, IEnumerable<string?> allowedOrigins)
    {
        var headers = new List<KeyValuePair<string, string>>();

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                headers.Add(new(name, value.Trim()));
        }

        Add(options.ContentSecurityPolicyReportOnly ? "Content-Security-Policy-Report-Only" : "Content-Security-Policy",
            ResolveContentSecurityPolicy(options.ContentSecurityPolicy, keycloakAuthServerUrl, allowedOrigins));
        Add("X-Frame-Options", options.FrameOptions);
        Add("X-Content-Type-Options", options.ContentTypeOptions);
        Add("Referrer-Policy", options.ReferrerPolicy);
        Add("Cross-Origin-Opener-Policy", options.CrossOriginOpenerPolicy);
        Add("Permissions-Policy", options.PermissionsPolicy);

        return [.. headers];
    }

    // {keycloak} = the origin of Keycloak:auth-server-url; {allowedOrigins} = the Cors:AllowedOrigins origins.
    public static string ResolveContentSecurityPolicy(
        string? policy, string? keycloakAuthServerUrl, IEnumerable<string?> allowedOrigins)
    {
        if (string.IsNullOrWhiteSpace(policy))
            return "";

        var keycloakOrigin = SecurityStartupChecks.TryGetOrigin(keycloakAuthServerUrl, out var origin) ? origin : "";
        var spaOrigins = string.Join(' ', allowedOrigins
            .Select(o => SecurityStartupChecks.TryGetOrigin(o, out var spaOrigin) ? spaOrigin : null)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase));

        var resolved = policy
            .Replace("{keycloak}", keycloakOrigin, StringComparison.OrdinalIgnoreCase)
            .Replace("{allowedOrigins}", spaOrigins, StringComparison.OrdinalIgnoreCase);

        // An empty placeholder leaves a double space (or "x ;"), which is valid but noisy in DevTools.
        return RepeatedSpaces().Replace(resolved, " ").Replace(" ;", ";").Trim();
    }

    [GeneratedRegex(" {2,}")]
    private static partial Regex RepeatedSpaces();
}

public static class SecurityHeadersExtensions
{
    // A no-op when SecurityHeaders:Enabled is set to false (the opt-out for apps the default policy breaks).
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<SecurityHeadersOptions>>().Value;
        return options.Enabled ? app.UseMiddleware<SecurityHeadersMiddleware>() : app;
    }
}
