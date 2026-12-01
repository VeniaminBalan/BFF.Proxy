using Bff.Proxy;

namespace BFF.Proxy.Tests.Unit;

[Category("Unit")]
public class SecurityHeadersPolicyTests
{
    [Test]
    public void Placeholders_resolve_to_origins_and_skip_unusable_entries() =>
        Assert.That(
            SecurityHeadersMiddleware.ResolveContentSecurityPolicy(
                "form-action 'self' {keycloak} {allowedOrigins}; frame-ancestors 'none'",
                "https://auth.example.com/some/path/",
                ["https://app.example.com/", "not a url", "https://*.example.com", "http://localhost:5173", "https://APP.example.com"]),
            Is.EqualTo("form-action 'self' https://auth.example.com https://app.example.com http://localhost:5173; frame-ancestors 'none'"));

    [Test]
    public void Empty_placeholders_leave_no_stray_spaces() =>
        Assert.That(
            SecurityHeadersMiddleware.ResolveContentSecurityPolicy("form-action 'self' {keycloak} {allowedOrigins}; base-uri 'self'", null, []),
            Is.EqualTo("form-action 'self'; base-uri 'self'"));

    [Test]
    public void Empty_values_are_not_sent()
    {
        var headers = SecurityHeadersMiddleware.BuildHeaders(
            new SecurityHeadersOptions { ContentSecurityPolicy = " ", FrameOptions = "", PermissionsPolicy = null },
            "https://auth.example.com",
            []);

        Assert.That(headers.Select(h => h.Key), Is.EquivalentTo(new[]
        {
            "X-Content-Type-Options", "Referrer-Policy", "Cross-Origin-Opener-Policy"
        }));
    }
}
