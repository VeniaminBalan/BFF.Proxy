using Microsoft.Extensions.Options;

namespace Bff.Proxy.Csrf;

// Issue a (non-HttpOnly) double-submit CSRF cookie for every authenticated session.
// It isn't meant to be read by the SPA directly - the BFF and SPA are on different
// origins in dev, so the SPA can't see this cookie's value via document.cookie anyway.
// Instead the value is handed back in the /bff/me response body, and the SPA echoes
// it in the X-CSRF-Token header on state-changing requests.
//
// With Csrf:BindToSession the token comes from the server-side session instead. The cookie then only carries it
// for the one anonymous case: a logout form posted after the session has already expired.
public class CsrfCookieMiddleware(RequestDelegate next, IHostEnvironment environment, IOptions<CsrfOptions> options)
{
    private readonly bool _bindToSession = options.Value.BindToSession;
    private readonly string _cookieName = CsrfConstants.ActiveCookieName(options.Value.BindToSession, environment);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            if (_bindToSession)
                await IssueSessionBoundCookieAsync(context);
            else
                IssueDoubleSubmitCookie(context);
        }

        await next(context);
    }

    private void IssueDoubleSubmitCookie(HttpContext context)
    {
        var existingToken = context.Request.Cookies[CsrfConstants.CookieName];
        if (string.IsNullOrEmpty(existingToken))
        {
            var newToken = CsrfConstants.NewToken();
            context.Response.Cookies.Append(CsrfConstants.CookieName, newToken, CookieOptions());
            context.Items[CsrfConstants.CookieName] = newToken;
        }
        else
        {
            context.Items[CsrfConstants.CookieName] = existingToken;
        }
    }

    private async Task IssueSessionBoundCookieAsync(HttpContext context)
    {
        var sessionToken = await CsrfConstants.GetSessionTokenAsync(context);
        if (string.IsNullOrEmpty(sessionToken))
            return; // OnSigningIn/OnValidatePrincipal always add one; without it every unsafe request gets a 403.

        // Rewritten whenever it differs, so a new login replaces the previous session's (or a planted) value.
        if (context.Request.Cookies[_cookieName] != sessionToken)
            context.Response.Cookies.Append(_cookieName, sessionToken, CookieOptions());

        // A bff-csrf cookie left over from before __Host-bff-csrf was in use would otherwise linger forever.
        if (_cookieName != CsrfConstants.CookieName && context.Request.Cookies.ContainsKey(CsrfConstants.CookieName))
            context.Response.Cookies.Delete(CsrfConstants.CookieName, new CookieOptions { Path = "/" });

        context.Items[CsrfConstants.CookieName] = sessionToken;
    }

    private CookieOptions CookieOptions() => new()
    {
        HttpOnly = false,
        SameSite = SameSiteMode.Lax,
        Secure = !environment.IsDevelopment(),
        Path = "/"
    };
}
