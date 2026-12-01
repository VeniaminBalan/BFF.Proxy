using System.Net;
using Bff.Proxy.Csrf;
using BFF.Proxy.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace BFF.Proxy.Tests.Integration;

// Production-only behaviour. TestServer with an https base address stands in for TLS.
public class ProductionHardeningTests : BffIntegrationTest
{
    private const string PublicHost = "https://bff.example.test";

    protected override string Environment => "Production";

    // Production requires an https authority (RequireHttpsMetadata), checked on every request by the OIDC
    // handler. None of these tests talk to Keycloak, so it never has to resolve.
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["AllowedHosts"] = "bff.example.test",
        ["Keycloak:auth-server-url"] = "https://keycloak.example.test"
    };

    private static string SetCookie(HttpResponseMessage response, string cookieName) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(cookieName + "=", StringComparison.Ordinal));

    [Test]
    public async Task Session_cookie_uses_the_host_prefix_and_is_secure()
    {
        using var response = await AnonymousClient(PublicHost).Http.PostAsJsonAsync(TestSignInStartupFilter.Path, NewSession());
        var cookie = SetCookie(response, "__Host-bff-session").ToLowerInvariant();

        Assert.Multiple(() =>
        {
            Assert.That(cookie, Does.Contain("secure"));
            Assert.That(cookie, Does.Contain("httponly"));
            Assert.That(cookie, Does.Contain("path=/;").Or.EndWith("path=/"));
            Assert.That(cookie, Does.Not.Contain("domain="), "__Host- cookies must not set Domain");
        });
    }

    [Test]
    public async Task Csrf_cookie_is_secure()
    {
        var client = await SignedInClientAsync(baseAddress: PublicHost);

        using var response = await client.Http.GetAsync("/bff/me");

        Assert.That(SetCookie(response, CsrfConstants.CookieName).ToLowerInvariant(), Does.Contain("secure"));
    }

    [Test]
    public async Task Https_responses_carry_hsts()
    {
        using var response = await AnonymousClient(PublicHost).Http.GetAsync("/bff/me");

        Assert.That(response.Headers.Contains("Strict-Transport-Security"), Is.True);
    }

    [Test]
    public async Task Unknown_host_header_is_rejected()
    {
        using var response = await AnonymousClient("https://evil.example.test").Http.GetAsync("/bff/me");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [TestCase("/health")]
    [TestCase("/alive")]
    public async Task Development_health_endpoints_are_not_exposed(string path)
    {
        using var response = await AnonymousClient(PublicHost).Http.GetAsync(path);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}

// Csrf:BindToSession outside Development: the cookie moves to the __Host- prefix, so a sibling subdomain can't set it.
public class ProductionSessionBoundCsrfTests : BffIntegrationTest
{
    private const string PublicHost = "https://bff.example.test";

    protected override string Environment => "Production";

    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["AllowedHosts"] = "bff.example.test",
        ["Keycloak:auth-server-url"] = "https://keycloak.example.test",
        ["Csrf:BindToSession"] = "true"
    };

    private static IEnumerable<string> SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];

    [Test]
    public async Task Csrf_cookie_uses_the_host_prefix()
    {
        var client = await SignedInClientAsync(baseAddress: PublicHost);

        using var response = await client.Http.GetAsync("/bff/me");
        var setCookies = SetCookies(response).ToList();
        var cookie = setCookies.Single(c => c.StartsWith(CsrfConstants.HostCookieName + "=", StringComparison.Ordinal))
            .ToLowerInvariant();

        Assert.Multiple(() =>
        {
            Assert.That(cookie, Does.Contain("secure"));
            Assert.That(cookie, Does.Contain("path=/;").Or.EndWith("path=/"));
            Assert.That(cookie, Does.Not.Contain("domain="), "__Host- cookies must not set Domain");
            Assert.That(setCookies, Has.None.StartsWith(CsrfConstants.CookieName + "="));
        });
    }

    [Test]
    public async Task Leftover_legacy_csrf_cookie_is_deleted()
    {
        var client = await SignedInClientAsync(baseAddress: PublicHost);
        client.Cookies.Add(client.BaseAddress, new Cookie(CsrfConstants.CookieName, "old") { Path = "/", Secure = true });

        await client.GetMeAsync();

        Assert.That(client.GetCookie(CsrfConstants.CookieName), Is.Null);
    }

    [Test]
    public async Task Unsafe_call_with_the_session_token_reaches_the_backend()
    {
        var client = await SignedInClientAsync(baseAddress: PublicHost);

        using var response = await client.SendWithCsrfAsync(HttpMethod.Post, "/api/items");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Logout_deletes_the_host_prefixed_csrf_cookie()
    {
        // Sign-out redirects to Keycloak's end-session endpoint, which Production would otherwise discover over https.
        using var factory = Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                options.Configuration = new OpenIdConnectConfiguration
                {
                    EndSessionEndpoint = "https://keycloak.example.test/realms/test/protocol/openid-connect/logout"
                })));
        using var client = new BffClient(factory, new Uri(PublicHost));
        await client.SignInAsync(NewSession());
        var token = await client.GetCsrfTokenAsync();
        Assert.That(client.GetCookie(CsrfConstants.HostCookieName), Is.Not.Null);

        using var response = await client.Http.PostAsync("/bff/logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { [CsrfConstants.FormFieldName] = token }));

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(client.GetCookie(CsrfConstants.HostCookieName), Is.Null);
        });
    }
}
