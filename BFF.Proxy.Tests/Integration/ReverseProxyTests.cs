using System.Net;
using Bff.Proxy.Csrf;
using BFF.Proxy.Tests.Integration.Infrastructure;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace BFF.Proxy.Tests.Integration;

public class ReverseProxyTests : BffIntegrationTest
{
    [Test]
    public async Task Api_calls_are_forwarded_with_the_session_access_token()
    {
        var session = NewSession();
        var client = await SignedInClientAsync(session);

        using var response = await client.Http.GetAsync("/api/orders/42?expand=lines");

        var forwarded = BackendRequests.Single();
        Assert.Multiple(async () =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("backend-ok"));
            Assert.That(forwarded.RequestMessage!.Path, Is.EqualTo("/api/orders/42"));
            Assert.That(forwarded.RequestMessage!.RawQuery, Is.EqualTo("?expand=lines"));
            Assert.That(Header(forwarded, "Authorization"), Is.EqualTo($"Bearer {session.AccessToken}"));
        });
    }

    [Test]
    public async Task Client_supplied_authorization_header_is_replaced()
    {
        var session = NewSession();
        var client = await SignedInClientAsync(session);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/orders");
        request.Headers.Add("Authorization", "Bearer attacker-token");
        using (await client.Http.SendAsync(request)) { }

        Assert.That(Header(BackendRequests.Single(), "Authorization"), Is.EqualTo($"Bearer {session.AccessToken}"));
    }

    [Test]
    public async Task Browser_cookies_are_not_forwarded_to_the_backend()
    {
        var client = await SignedInClientAsync();
        await client.GetCsrfTokenAsync(); // make sure the CSRF cookie exists too
        client.Cookies.Add(client.BaseAddress, new Cookie("tracking", "123"));

        using (await client.Http.GetAsync("/api/orders")) { }

        Assert.That(Header(BackendRequests.Single(), "Cookie"), Is.Null);
    }

    [Test]
    public async Task Session_without_access_token_forwards_no_authorization_header()
    {
        var client = await SignedInClientAsync(NewSession() with { AccessToken = null });

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/orders");
        request.Headers.Add("Authorization", "Bearer attacker-token");
        using (await client.Http.SendAsync(request)) { }

        Assert.That(Header(BackendRequests.Single(), "Authorization"), Is.Null);
    }

    [Test]
    public async Task Backend_response_headers_pass_through_unless_restricted()
    {
        var client = await SignedInClientAsync();
        LeakyBackendResponse.Stub(Backend);

        using var response = await client.Http.GetAsync(LeakyBackendResponse.Path);

        Assert.Multiple(() =>
        {
            Assert.That(LeakyBackendResponse.Values(response, "Set-Cookie"), Has.Some.StartsWith("backend-cookie="));
            Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Origin"), Is.EqualTo(new[] { "https://evil.test" }));
            Assert.That(LeakyBackendResponse.Values(response, "Server"), Is.Not.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "Clear-Site-Data"), Is.Not.Empty);
        });
    }
}

// A backend that tries to set cookies and CORS headers on the BFF's origin.
internal static class LeakyBackendResponse
{
    public const string Path = "/api/leaky";

    public static void Stub(WireMockServer backend) =>
        backend.Given(Request.Create().WithPath(Path))
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Set-Cookie", "backend-cookie=1; Path=/")
                .WithHeader("Access-Control-Allow-Origin", "https://evil.test")
                .WithHeader("Access-Control-Allow-Credentials", "true")
                .WithHeader("Server", "backend-server/1.0")
                .WithHeader("Clear-Site-Data", "\"cookies\"")
                .WithHeader("X-Internal-Trace", "node-7")
                .WithHeader("X-Request-Id", "abc")
                .WithBody("backend-ok"));

    public static string[] Values(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? values.ToArray()
            : [];
}

// ReverseProxy:RestrictResponseHeaders: backend values of blocked headers are dropped, the BFF's own survive.
public class RestrictedResponseHeadersTests : BffIntegrationTest
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["ReverseProxy:RestrictResponseHeaders"] = "true",
        ["ReverseProxy:AdditionalBlockedResponseHeaders:0"] = "X-Internal-*"
    };

    [SetUp]
    public void StubLeakyBackend() => LeakyBackendResponse.Stub(Backend);

    [Test]
    public async Task Blocked_backend_headers_are_stripped_and_other_headers_pass_through()
    {
        var client = await SignedInClientAsync();
        await client.GetCsrfTokenAsync(); // the CSRF cookie already exists, so the BFF sets no cookie of its own

        using var response = await client.Http.GetAsync(LeakyBackendResponse.Path);

        Assert.Multiple(async () =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("backend-ok"));
            Assert.That(LeakyBackendResponse.Values(response, "Set-Cookie"), Is.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Origin"), Is.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Credentials"), Is.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "Server"), Is.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "Clear-Site-Data"), Is.Empty);
            Assert.That(LeakyBackendResponse.Values(response, "X-Internal-Trace"), Is.Empty, "additional prefix entry");
            Assert.That(LeakyBackendResponse.Values(response, "X-Request-Id"), Is.EqualTo(new[] { "abc" }));
        });
    }

    [Test]
    public async Task The_bffs_own_cors_headers_and_csrf_cookie_survive_on_a_proxied_response()
    {
        // First request of the session: CsrfCookieMiddleware sets the CSRF cookie on this proxied response.
        var client = await SignedInClientAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, LeakyBackendResponse.Path);
        request.Headers.Add("Origin", BffFactory.SpaOrigin);

        using var response = await client.Http.SendAsync(request);
        var setCookies = LeakyBackendResponse.Values(response, "Set-Cookie");

        Assert.Multiple(() =>
        {
            Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Origin"), Is.EqualTo(new[] { BffFactory.SpaOrigin }));
            Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Credentials"), Is.EqualTo(new[] { "true" }));
            Assert.That(setCookies, Has.Some.StartsWith(CsrfConstants.CookieName + "="));
            Assert.That(setCookies, Has.None.StartsWith("backend-cookie="));
        });
    }

    [Test]
    public async Task Backend_cors_headers_are_dropped_for_an_origin_the_bff_does_not_allow()
    {
        var client = await SignedInClientAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, LeakyBackendResponse.Path);
        request.Headers.Add("Origin", "https://evil.test");

        using var response = await client.Http.SendAsync(request);

        Assert.That(LeakyBackendResponse.Values(response, "Access-Control-Allow-Origin"), Is.Empty);
    }
}
