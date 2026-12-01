using BFF.Proxy.Tests.Integration.Infrastructure;
using WireMock.Server;

namespace BFF.Proxy.Tests.Integration;

// Misconfiguration must stop the app at startup, not surface as broken logins later.
[Category("Integration")]
public class StartupValidationTests
{
    private static string AllMessages(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? e = exception; e is not null; e = e.InnerException)
            messages.Add(e.Message);
        if (exception is AggregateException aggregate)
            messages.AddRange(aggregate.InnerExceptions.Select(AllMessages));
        return string.Join(" | ", messages);
    }

    private static Exception? StartAndCatch(string environment, Dictionary<string, string?> overrides)
    {
        using var keycloak = new FakeKeycloak();
        using var backend = WireMockServer.Start();
        using var factory = new BffFactory(keycloak.Connection, backend.Url!, environment, overrides);
        try
        {
            using var client = factory.CreateClient();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Test]
    public void Missing_backend_address_fails_startup()
    {
        var error = StartAndCatch("Development", new() { ["ReverseProxy:BackendAddress"] = "" });

        Assert.That(error, Is.Not.Null, "startup should fail");
        Assert.That(AllMessages(error!), Does.Contain("ReverseProxy:BackendAddress"));
    }

    // appsettings.json ships the Keycloak keys as empty strings, so "missing" means "empty" in practice.
    [TestCase("Keycloak:realm")]
    [TestCase("Keycloak:auth-server-url")]
    [TestCase("Keycloak:resource")]
    [TestCase("Keycloak:credentials:secret")]
    public void Empty_keycloak_setting_fails_startup(string key)
    {
        var error = StartAndCatch("Development", new() { [key] = "" });

        Assert.That(error, Is.Not.Null, $"startup should fail when {key} is empty");
        Assert.That(AllMessages(error!), Does.Contain("Keycloak"));
    }

    // Nothing listens on port 1 and abortConnect=false lets the multiplexer start anyway, so a test that gets past
    // the strict checks never needs a real Redis.
    private const string UnreachableInsecureRedis = "127.0.0.1:1,abortConnect=false,connectTimeout=200";
    private const string UnreachableSecureRedis = "127.0.0.1:1,password=secret,ssl=true,abortConnect=false,connectTimeout=200";

    // Production requires an https authority; nothing here talks to Keycloak.
    private static Dictionary<string, string?> Production(Dictionary<string, string?> overrides)
    {
        overrides["Keycloak:auth-server-url"] = "https://keycloak.example.test";
        return overrides;
    }

    [Test]
    public void Insecure_redis_fails_startup_outside_development_when_a_secure_connection_is_required()
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["ConnectionStrings:Redis"] = UnreachableInsecureRedis,
            ["Redis:RequireSecureConnection"] = "true"
        }));

        Assert.That(error, Is.Not.Null, "startup should fail");
        Assert.That(AllMessages(error!), Does.Contain("Redis:RequireSecureConnection"));
    }

    [Test]
    public void Insecure_redis_is_allowed_in_development_even_when_a_secure_connection_is_required()
    {
        var error = StartAndCatch("Development", new()
        {
            ["ConnectionStrings:Redis"] = UnreachableInsecureRedis,
            ["Redis:RequireSecureConnection"] = "true"
        });

        Assert.That(error, Is.Null);
    }

    [Test]
    public void Secure_redis_passes_the_strict_check()
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["ConnectionStrings:Redis"] = UnreachableSecureRedis,
            ["Redis:RequireSecureConnection"] = "true",
            ["DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "bff-test-keys-" + Guid.NewGuid().ToString("N")),
            ["DataProtection:RequireKeyEncryption"] = "false"
        }));

        Assert.That(error, Is.Null);
    }

    [Test]
    public void Unencrypted_data_protection_keys_fail_startup_by_default()
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["ConnectionStrings:Redis"] = UnreachableSecureRedis
        }));

        Assert.That(error, Is.Not.Null, "startup should fail");
        Assert.That(AllMessages(error!), Does.Contain("DataProtection:RequireKeyEncryption"));
    }

    [Test]
    public void Unencrypted_data_protection_keys_are_allowed_in_development()
    {
        var error = StartAndCatch("Development", new()
        {
            ["ConnectionStrings:Redis"] = UnreachableInsecureRedis
        });

        Assert.That(error, Is.Null);
    }

    [TestCase("http://app.example.test", TestName = "Plain http origin")]
    [TestCase("https://localhost:5173", TestName = "Localhost origin")]
    [TestCase("https://app.example.test/", TestName = "Origin with a trailing slash")]
    [TestCase("https://*.example.test", TestName = "Wildcard origin")]
    public void Invalid_cors_origin_fails_startup_when_strict_validation_is_on(string origin)
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["Cors:AllowedOrigins:0"] = origin,
            ["Cors:StrictOriginValidation"] = "true"
        }));

        Assert.That(error, Is.Not.Null, "startup should fail");
        Assert.That(AllMessages(error!), Does.Contain("Cors:StrictOriginValidation").And.Contain(origin));
    }

    [Test]
    public void Valid_cors_origins_pass_strict_validation()
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["Cors:AllowedOrigins:0"] = "https://app.example.test",
            ["Cors:AllowedOrigins:1"] = "https://admin.example.test:8443",
            ["Cors:StrictOriginValidation"] = "true"
        }));

        Assert.That(error, Is.Null);
    }

    [Test]
    public void Strict_cors_validation_is_skipped_in_development()
    {
        var error = StartAndCatch("Development", new()
        {
            ["Cors:AllowedOrigins:0"] = "http://localhost:5173",
            ["Cors:StrictOriginValidation"] = "true"
        });

        Assert.That(error, Is.Null);
    }

    [Test]
    public void With_every_hardening_flag_off_risky_settings_only_warn()
    {
        var error = StartAndCatch("Production", Production(new()
        {
            ["ConnectionStrings:Redis"] = UnreachableInsecureRedis,
            ["Cors:AllowedOrigins:0"] = "http://localhost:5173/",
            ["DataProtection:RequireKeyEncryption"] = "false"
        }));

        Assert.That(error, Is.Null);
    }
}
