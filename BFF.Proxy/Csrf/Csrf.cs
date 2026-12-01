using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;

namespace Bff.Proxy.Csrf;

public static class CsrfConstants
{
    public const string CookieName = "bff-csrf";

    // Used instead of CookieName outside Development when Csrf:BindToSession is on. The __Host- prefix makes the
    // browser reject the cookie unless it is Secure, Path=/ and has no Domain, so a sibling subdomain cannot plant it.
    public const string HostCookieName = "__Host-bff-csrf";

    public const string HeaderName = "X-CSRF-Token";

    // Form field accepted instead of the header on endpoints marked with RequireCsrfFormToken().
    public const string FormFieldName = "csrfToken";

    // AuthenticationProperties.Items key of the session-bound token (Csrf:BindToSession). It lives in the
    // server-side ticket, so the browser can neither read nor replace it.
    public const string SessionItemKey = ".bff.csrf";

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static async Task<string?> GetSessionTokenAsync(HttpContext context)
    {
        // The cookie handler caches its result, so this reads the ticket UseAuthentication already loaded.
        var authResult = await context.AuthenticateAsync();
        return authResult.Properties?.Items.TryGetValue(SessionItemKey, out var token) == true ? token : null;
    }

    // The legacy name stays in Development: __Host- cookies need Secure, which plain-http localhost can't provide.
    public static string ActiveCookieName(bool bindToSession, IHostEnvironment environment) =>
        bindToSession && !environment.IsDevelopment() ? HostCookieName : CookieName;

    public static bool TokensMatch(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }
}

// "Csrf" config section.
public sealed class CsrfOptions
{
    public const string SectionName = "Csrf";

    // Off: the double-submit cookie is the reference value (a cookie planted from a sibling subdomain would pass).
    // On: authenticated requests are checked against a token stored in the server-side session, new per login.
    public bool BindToSession { get; set; }
}

// Endpoint metadata for endpoints the SPA reaches with a top-level <form> POST (a navigation, so the browser can
// follow the redirect chain), which cannot carry a custom header. On such endpoints the CSRF token may arrive as
// the "csrfToken" form field, and it is enforced even without an authenticated session - a cross-site POST never
// carries the SameSite=Lax cookies, so it would otherwise look anonymous and skip the check.
public sealed class CsrfFormTokenMetadata;

public static class CsrfEndpointExtensions
{
    public static TBuilder RequireCsrfFormToken<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new CsrfFormTokenMetadata());
}
