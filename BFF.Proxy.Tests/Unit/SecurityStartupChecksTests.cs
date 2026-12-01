using Bff.Proxy;

namespace BFF.Proxy.Tests.Unit;

[Category("Unit")]
public class SecurityStartupChecksTests
{
    [TestCase("https://app.example.com")]
    [TestCase("https://app.example.com:8443")]
    [TestCase("https://xn--bcher-kva.example")]
    public void Bare_https_origin_is_valid(string origin) =>
        Assert.That(SecurityStartupChecks.GetCorsOriginProblem(origin), Is.Null);

    [TestCase("http://app.example.com", "https", TestName = "Plain http")]
    [TestCase("https://app.example.com/", "trailing", TestName = "Trailing slash")]
    [TestCase("https://app.example.com/app", "path", TestName = "Path")]
    [TestCase("https://app.example.com?x=1", "query", TestName = "Query")]
    [TestCase("https://app.example.com#top", "fragment", TestName = "Fragment")]
    [TestCase("https://user@app.example.com", "bare origin", TestName = "User info")]
    [TestCase("https://localhost:5173", "localhost", TestName = "Localhost")]
    [TestCase("https://127.0.0.1", "loopback", TestName = "IPv4 loopback")]
    [TestCase("https://[::1]", "loopback", TestName = "IPv6 loopback")]
    [TestCase("https://app.localhost", "localhost", TestName = "Localhost subdomain")]
    [TestCase("https://*.example.com", "wildcard", TestName = "Wildcard host")]
    [TestCase("*", "wildcard", TestName = "Any origin")]
    [TestCase("app.example.com", "absolute", TestName = "Not absolute")]
    [TestCase("", "empty", TestName = "Empty")]
    public void Invalid_origin_is_reported_with_the_reason(string origin, string reasonFragment) =>
        Assert.That(SecurityStartupChecks.GetCorsOriginProblem(origin), Does.Contain(reasonFragment));

    [TestCase("redis:6379", TestName = "No password, no TLS")]
    [TestCase("redis:6379,password=secret", TestName = "Password without TLS")]
    [TestCase("redis:6380,ssl=true", TestName = "TLS without password")]
    [TestCase("redis:6380,password=secret,ssl=false", TestName = "TLS explicitly off")]
    public void Redis_connection_without_password_and_tls_is_insecure(string connectionString) =>
        Assert.That(SecurityStartupChecks.IsRedisInsecure(connectionString), Is.True);

    [TestCase("redis:6380,password=secret,ssl=true")]
    [TestCase("redis:6380,user=bff,password=secret,ssl=true,abortConnect=false")]
    public void Redis_connection_with_password_and_tls_is_secure(string connectionString) =>
        Assert.That(SecurityStartupChecks.IsRedisInsecure(connectionString), Is.False);
}
