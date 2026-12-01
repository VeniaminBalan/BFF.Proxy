using System.Net;
using BFF.Proxy.Tests.Integration.Infrastructure;
using BFF.Proxy.Tests.Integration.Samples;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace BFF.Proxy.Tests.Integration;

internal static class ResponseHeaders
{
    public static string? Get(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : null;
}

public class SecurityHeadersDisabledTests : BffIntegrationTest
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["SecurityHeaders:Enabled"] = "false"
    };

    [Test]
    public async Task No_security_headers_are_sent_when_opted_out()
    {
        using var response = await AnonymousClient().Http.GetAsync("/bff/me");

        Assert.Multiple(() =>
        {
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "X-Frame-Options"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "X-Content-Type-Options"), Is.Null);
        });
    }
}

// No settings: the headers are on by default.
public class SecurityHeadersTests : BffIntegrationTest
{
    protected override string CreateContentRoot() =>
        DisposeAfterFixture(SampleLayout.Create())
            .WriteFile("wwwroot/index.html", "<!doctype html><title>spa</title><script src=\"/app.js\"></script>")
            .WriteFile("wwwroot/app.js", "console.log('spa');")
            .ContentRoot;

    [TestCase("/bff/me", HttpStatusCode.Unauthorized, TestName = "BFF endpoint")]
    [TestCase("/orders/42", HttpStatusCode.OK, TestName = "SPA fallback")]
    [TestCase("/app.js", HttpStatusCode.OK, TestName = "Static file")]
    public async Task Every_response_carries_the_default_security_headers(string path, HttpStatusCode expectedStatus)
    {
        using var response = await AnonymousClient().Http.GetAsync(path);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy"), Does.StartWith("default-src 'self'; script-src 'self';"));
            Assert.That(ResponseHeaders.Get(response, "X-Frame-Options"), Is.EqualTo("DENY"));
            Assert.That(ResponseHeaders.Get(response, "X-Content-Type-Options"), Is.EqualTo("nosniff"));
            Assert.That(ResponseHeaders.Get(response, "Referrer-Policy"), Is.EqualTo("strict-origin-when-cross-origin"));
            Assert.That(ResponseHeaders.Get(response, "Cross-Origin-Opener-Policy"), Is.EqualTo("same-origin"));
            Assert.That(ResponseHeaders.Get(response, "Permissions-Policy"), Is.Null, "empty by default");
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy-Report-Only"), Is.Null);
        });
    }

    [Test]
    public async Task Csp_placeholders_resolve_to_the_keycloak_and_spa_origins()
    {
        using var response = await AnonymousClient().Http.GetAsync("/bff/me");
        var csp = ResponseHeaders.Get(response, "Content-Security-Policy");
        var keycloakOrigin = new Uri(Keycloak.BaseUrl).GetLeftPart(UriPartial.Authority);

        Assert.Multiple(() =>
        {
            Assert.That(csp, Does.Contain($"form-action 'self' {keycloakOrigin} {BffFactory.SpaOrigin}; frame-ancestors 'none'"));
            Assert.That(csp, Does.Not.Contain("{"));
        });
    }

    [Test]
    public async Task A_backend_csp_on_a_proxied_response_is_kept()
    {
        Backend.Given(Request.Create().WithPath("/api/swagger"))
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Security-Policy", "default-src 'none'; script-src 'self' 'unsafe-inline'")
                .WithBody("swagger"));
        var client = await SignedInClientAsync();

        using var response = await client.Http.GetAsync("/api/swagger");

        Assert.Multiple(() =>
        {
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy"), Is.EqualTo("default-src 'none'; script-src 'self' 'unsafe-inline'"));
            Assert.That(ResponseHeaders.Get(response, "X-Frame-Options"), Is.EqualTo("DENY"), "headers the backend didn't send are still added");
        });
    }
}

public class CustomizedSecurityHeadersTests : BffIntegrationTest
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["SecurityHeaders:Enabled"] = "true",
        ["SecurityHeaders:ContentSecurityPolicy"] = "default-src 'self'; form-action 'self' {allowedOrigins}",
        ["SecurityHeaders:ContentSecurityPolicyReportOnly"] = "true",
        ["SecurityHeaders:FrameOptions"] = "",
        ["SecurityHeaders:CrossOriginOpenerPolicy"] = "",
        ["SecurityHeaders:PermissionsPolicy"] = "camera=(), microphone=()"
    };

    [Test]
    public async Task Report_only_mode_and_empty_values_are_honoured()
    {
        using var response = await AnonymousClient().Http.GetAsync("/bff/me");

        Assert.Multiple(() =>
        {
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy-Report-Only"),
                Is.EqualTo($"default-src 'self'; form-action 'self' {BffFactory.SpaOrigin}"));
            Assert.That(ResponseHeaders.Get(response, "X-Frame-Options"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "Cross-Origin-Opener-Policy"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "X-Content-Type-Options"), Is.EqualTo("nosniff"));
            Assert.That(ResponseHeaders.Get(response, "Permissions-Policy"), Is.EqualTo("camera=(), microphone=()"));
        });
    }
}

public class EmptyContentSecurityPolicyTests : BffIntegrationTest
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["SecurityHeaders:Enabled"] = "true",
        ["SecurityHeaders:ContentSecurityPolicy"] = ""
    };

    [Test]
    public async Task An_empty_policy_sends_no_csp_header()
    {
        using var response = await AnonymousClient().Http.GetAsync("/bff/me");

        Assert.Multiple(() =>
        {
            Assert.That(ResponseHeaders.Get(response, "Content-Security-Policy"), Is.Null);
            Assert.That(ResponseHeaders.Get(response, "X-Frame-Options"), Is.EqualTo("DENY"));
        });
    }
}
