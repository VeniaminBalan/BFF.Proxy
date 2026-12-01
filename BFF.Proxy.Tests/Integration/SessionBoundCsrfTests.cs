using System.Net;
using Bff.Proxy.Csrf;
using BFF.Proxy.Tests.Integration.Infrastructure;

namespace BFF.Proxy.Tests.Integration;

// Csrf:BindToSession: the reference token lives in the server-side session, not in the cookie. Development keeps
// the bff-csrf cookie name (no __Host- prefix over plain http); ProductionHardeningTests covers the prefix.
public class SessionBoundCsrfTests : BffIntegrationTest
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["Csrf:BindToSession"] = "true"
    };

    private static HttpRequestMessage WithCsrfHeader(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add(CsrfConstants.HeaderName, token);
        return request;
    }

    private static FormUrlEncodedContent LogoutForm(string csrfToken) =>
        new(new Dictionary<string, string> { [CsrfConstants.FormFieldName] = csrfToken });

    [Test]
    public async Task Me_returns_the_session_token_and_mirrors_it_in_the_csrf_cookie()
    {
        var client = await SignedInClientAsync();

        var first = await client.GetCsrfTokenAsync();
        var second = await client.GetCsrfTokenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(Uri.UnescapeDataString(client.GetCookie(CsrfConstants.CookieName)!.Value), Is.EqualTo(first));
        });
    }

    [Test]
    public async Task Csrf_header_is_accepted_without_any_csrf_cookie()
    {
        var client = await SignedInClientAsync();
        var token = await client.GetCsrfTokenAsync();
        var sessionCookie = client.Cookies.GetCookies(client.BaseAddress).Single(c => c.Name.StartsWith("bff-session-"));

        // Only the session cookie: the token is checked against the session, not against a cookie.
        using var http = Factory.CreateDefaultClient(client.BaseAddress);
        var request = WithCsrfHeader(HttpMethod.Post, "/api/items", token);
        request.Headers.Add("Cookie", $"{sessionCookie.Name}={sessionCookie.Value}");
        using var response = await http.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(BackendRequests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Planted_csrf_cookie_with_a_matching_header_is_rejected()
    {
        var client = await SignedInClientAsync();
        await client.GetCsrfTokenAsync();

        // What a sibling subdomain could do: plant a cookie value it knows and send the same value as the header.
        client.Cookies.Add(client.BaseAddress, new Cookie(CsrfConstants.CookieName, "planted") { Path = "/" });
        using var response = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Post, "/api/items", "planted"));

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(BackendRequests, Is.Empty);
        });
    }

    [Test]
    public async Task Planted_csrf_cookie_is_overwritten_with_the_session_token()
    {
        var client = await SignedInClientAsync();
        var token = await client.GetCsrfTokenAsync();
        client.Cookies.Add(client.BaseAddress, new Cookie(CsrfConstants.CookieName, "planted") { Path = "/" });

        var me = await client.GetMeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me!.CsrfToken, Is.EqualTo(token));
            Assert.That(Uri.UnescapeDataString(client.GetCookie(CsrfConstants.CookieName)!.Value), Is.EqualTo(token));
        });
    }

    [Test]
    public async Task A_new_login_gets_a_new_token_and_the_previous_one_stops_working()
    {
        var client = await SignedInClientAsync();
        var previous = await client.GetCsrfTokenAsync();

        await client.SignInAsync(NewSession());
        var current = await client.GetCsrfTokenAsync();
        using var withPrevious = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Post, "/api/items", previous));
        using var withCurrent = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Post, "/api/items", current));

        Assert.Multiple(() =>
        {
            Assert.That(current, Is.Not.EqualTo(previous));
            Assert.That(withPrevious.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(withCurrent.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [Test]
    public async Task Session_created_before_the_upgrade_gets_a_token_on_its_next_request()
    {
        var client = await SignedInClientAsync(NewSession() with { WithoutSessionCsrfToken = true });

        var first = await client.GetCsrfTokenAsync();
        var second = await client.GetCsrfTokenAsync();
        using var response = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Post, "/api/items", first));

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.EqualTo(first), "the lazily added token must be stored in the session");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [Test]
    public async Task Org_switch_keeps_the_sessions_token()
    {
        var session = NewSession(refreshToken: "refresh-1");
        var client = await SignedInClientAsync(session);
        var token = await client.GetCsrfTokenAsync();
        Keycloak.StubSwitchOrganization(200);
        Keycloak.StubTokenRefresh(Keycloak.CreateAccessToken("user-1", session.Sid), "refresh-2");

        using var switchResponse = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Put, "/bff/orgs/switch", token,
            JsonContent.Create(new { organizationId = "globex-id" })));
        var afterSwitch = await client.GetCsrfTokenAsync();
        using var apiResponse = await client.Http.SendAsync(WithCsrfHeader(HttpMethod.Post, "/api/items", token));

        Assert.Multiple(() =>
        {
            Assert.That(switchResponse.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(afterSwitch, Is.EqualTo(token));
            Assert.That(apiResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [Test]
    public async Task Anonymous_logout_with_the_csrf_cookie_and_form_field_is_accepted()
    {
        // The session has expired, but the browser still holds the CSRF cookie and the SPA the token from /bff/me.
        var signedIn = await SignedInClientAsync();
        var token = await signedIn.GetCsrfTokenAsync();
        var csrfCookie = signedIn.GetCookie(CsrfConstants.CookieName)!;
        var anonymous = AnonymousClient();
        anonymous.Cookies.Add(anonymous.BaseAddress, new Cookie(csrfCookie.Name, csrfCookie.Value) { Path = "/" });

        using var response = await anonymous.Http.PostAsync("/bff/logout", LogoutForm(token));

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(response.Headers.Location?.ToString(), Does.StartWith(Keycloak.EndSessionEndpoint));
        });
    }

    [Test]
    public async Task Anonymous_logout_without_the_csrf_cookie_is_rejected()
    {
        using var response = await AnonymousClient().Http.PostAsync("/bff/logout", LogoutForm("guess"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Logout_with_the_session_token_in_the_form_field_ends_the_session()
    {
        var client = await SignedInClientAsync();
        var token = await client.GetCsrfTokenAsync();

        using var response = await client.Http.PostAsync("/bff/logout", LogoutForm(token));

        Assert.Multiple(async () =>
        {
            Assert.That(response.Headers.Location?.ToString(), Does.StartWith(Keycloak.EndSessionEndpoint));
            Assert.That(await client.GetMeAsync(), Is.Null);
            Assert.That(client.GetCookie(CsrfConstants.CookieName), Is.Null, "CSRF cookie should be cleared");
        });
    }
}
