using Bff.Proxy;

namespace BFF.Proxy.Tests.Unit;

[Category("Unit")]
public class BlockedResponseHeadersTests
{
    [TestCase("Set-Cookie")]
    [TestCase("set-cookie")]
    [TestCase("Access-Control-Allow-Origin")]
    [TestCase("access-control-allow-credentials")]
    [TestCase("Access-Control-Expose-Headers")]
    [TestCase("Clear-Site-Data")]
    [TestCase("Server")]
    [TestCase("X-Powered-By")]
    [TestCase("X-AspNet-Version")]
    [TestCase("X-AspNetMvc-Version")]
    public void Default_entries_are_blocked(string name) =>
        Assert.That(new BlockedResponseHeaders().IsBlocked(name), Is.True);

    [TestCase("Content-Type")]
    [TestCase("Content-Security-Policy")]
    [TestCase("X-Request-Id")]
    [TestCase("Set-Cookie2")]
    [TestCase("Access-Control")]
    public void Other_headers_are_not_blocked(string name) =>
        Assert.That(new BlockedResponseHeaders().IsBlocked(name), Is.False);

    [Test]
    public void Additional_entries_match_exact_names_and_trailing_star_prefixes()
    {
        var blocked = new BlockedResponseHeaders(["X-Debug", " X-Internal-* ", null, ""]);

        Assert.Multiple(() =>
        {
            Assert.That(blocked.IsBlocked("x-debug"), Is.True);
            Assert.That(blocked.IsBlocked("X-Debug-Info"), Is.False, "no '*', so exact match only");
            Assert.That(blocked.IsBlocked("X-Internal-Trace"), Is.True);
            Assert.That(blocked.IsBlocked("x-internal-"), Is.True);
            Assert.That(blocked.IsBlocked("X-Internals"), Is.False);
        });
    }

    [Test]
    public void A_bare_star_does_not_block_everything() =>
        Assert.That(new BlockedResponseHeaders(["*"]).IsBlocked("Content-Type"), Is.False);
}
