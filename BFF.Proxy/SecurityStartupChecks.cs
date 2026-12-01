using StackExchange.Redis;

namespace Bff.Proxy;

// Deployment checks for settings that would quietly weaken the BFF. Most hardening flags are off by default so an
// existing deployment keeps starting; outside Development a disabled protection (or a risky value) logs a warning,
// and a flag that is switched on turns its check into a startup failure. The exception is
// DataProtection:RequireKeyEncryption, on by default: keys stored unencrypted next to the tickets they decrypt
// make a Redis dump enough to read every user's tokens. Development is always exempt: local setups run
// plain-text Redis, http://localhost SPAs and no certificates.
public static class SecurityStartupChecks
{
    public sealed record InvalidCorsOrigin(string Origin, string Problem);

    // Whoever can read Redis gets the session tickets (and, without DataProtection:KeysPath, the keys that decrypt
    // them), so the connection needs both authentication and TLS.
    public static bool IsRedisInsecure(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        return string.IsNullOrEmpty(options.Password) || !options.Ssl;
    }

    public static bool AreDataProtectionKeysUnencrypted(IConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration["DataProtection:CertificatePath"]);

    public static IReadOnlyList<InvalidCorsOrigin> GetInvalidCorsOrigins(IConfiguration configuration) =>
        (configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
        .Select(origin => GetCorsOriginProblem(origin) is { } problem ? new InvalidCorsOrigin(origin, problem) : null)
        .OfType<InvalidCorsOrigin>()
        .ToList();

    // Every allowed origin gets credentialed access to the session, so each must be exactly one trusted https origin.
    // null = valid.
    public static string? GetCorsOriginProblem(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return "is empty";

        if (origin.Contains('*'))
            return "contains a wildcard";

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return "is not an absolute URL";

        if (uri.Scheme != Uri.UriSchemeHttps)
            return "is not https";

        // Browsers send the Origin header as scheme://host[:port] with nothing after it, so an entry with a path
        // (even a trailing '/'), query or fragment never matches and only hides the misconfiguration.
        if (origin.EndsWith('/') || uri.PathAndQuery != "/" || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
            return "must be a bare origin (no path, query, fragment or trailing '/')";

        if (uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return "is localhost or a loopback address";

        return null;
    }

    // scheme://host[:port] of an absolute http(s) URL, for places that need the origin of a configured value
    // (CSP sources). Unlike GetCorsOriginProblem this accepts http and localhost, which Development relies on.
    public static bool TryGetOrigin(string? value, out string origin)
    {
        origin = "";
        if (string.IsNullOrWhiteSpace(value) || value.Contains('*')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return false;

        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    // Runs in AddBffServicesAsync before the Redis connection is opened, so a failing check stops startup before
    // anything is sent over an insecure connection.
    public static void ThrowIfStrictChecksFail(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
            return;

        var errors = new List<string>();
        var redisConnectionString = configuration.GetConnectionString("Redis");
        var usesRedis = !string.IsNullOrWhiteSpace(redisConnectionString);

        if (usesRedis && configuration.GetValue<bool>("Redis:RequireSecureConnection")
                      && IsRedisInsecure(redisConnectionString!))
        {
            errors.Add("Redis:RequireSecureConnection is on, but ConnectionStrings:Redis has no password or does not " +
                       "set ssl=true.");
        }

        if (usesRedis && configuration.GetValue("DataProtection:RequireKeyEncryption", defaultValue: true)
                      && AreDataProtectionKeysUnencrypted(configuration))
        {
            errors.Add("DataProtection:RequireKeyEncryption is on, but DataProtection:CertificatePath is not set, so " +
                       "the Data Protection keys would be stored unencrypted.");
        }

        if (configuration.GetValue<bool>("Cors:StrictOriginValidation"))
        {
            errors.AddRange(GetInvalidCorsOrigins(configuration).Select(invalid =>
                $"Cors:StrictOriginValidation is on, but Cors:AllowedOrigins entry '{invalid.Origin}' {invalid.Problem}."));
        }

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" ", errors));
    }

    public static void LogWarnings(IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        if (environment.IsDevelopment())
            return;

        var redisConnectionString = configuration.GetConnectionString("Redis");
        if (!string.IsNullOrWhiteSpace(redisConnectionString) && IsRedisInsecure(redisConnectionString))
        {
            logger.LogWarning(
                "ConnectionStrings:Redis has no password or does not use TLS (ssl=true). Anyone who can reach Redis " +
                "can read or replace session tickets. Set Redis:RequireSecureConnection=true to enforce it");
        }

        foreach (var invalid in GetInvalidCorsOrigins(configuration))
        {
            logger.LogWarning(
                "Cors:AllowedOrigins entry {Origin} {Problem}. Every allowed origin gets credentialed access to the " +
                "session; set Cors:StrictOriginValidation=true to fail startup instead",
                invalid.Origin, invalid.Problem);
        }

        if (!configuration.GetValue("SecurityHeaders:Enabled", defaultValue: true))
        {
            logger.LogWarning(
                "SecurityHeaders:Enabled is set to false - no Content-Security-Policy or clickjacking protection is sent");
        }

        if (!configuration.GetValue<bool>("ReverseProxy:RestrictResponseHeaders"))
        {
            logger.LogWarning(
                "ReverseProxy:RestrictResponseHeaders is off - the backend can set cookies and CORS headers on this origin");
        }

        if (!configuration.GetValue<bool>("Csrf:BindToSession"))
        {
            logger.LogWarning(
                "Csrf:BindToSession is off - the CSRF token is a plain double-submit cookie that a sibling subdomain can plant");
        }
    }
}
