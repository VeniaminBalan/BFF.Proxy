using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Bff.Proxy;

// Response header names a proxied backend must not set on the BFF's origin (ReverseProxy:RestrictResponseHeaders).
// The browser attributes every /api response to the BFF, so a backend Set-Cookie could overwrite the BFF's own
// cookies, Access-Control-* could widen CORS for the whole origin, and Clear-Site-Data could wipe the session.
// An entry ending in '*' matches a name prefix ("X-Internal-*"); a bare "*" is ignored rather than blocking everything.
public sealed class BlockedResponseHeaders
{
    public static readonly IReadOnlyList<string> Defaults =
    [
        "Set-Cookie",
        "Access-Control-*",
        "Clear-Site-Data",
        "Server",
        "X-Powered-By",
        "X-AspNet-Version",
        "X-AspNetMvc-Version"
    ];

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _prefixes = [];

    public BlockedResponseHeaders(IEnumerable<string?>? additional = null)
    {
        foreach (var entry in Defaults.Concat(additional ?? []))
        {
            var name = entry?.Trim();
            if (string.IsNullOrEmpty(name))
                continue;

            if (name.EndsWith('*'))
            {
                if (name.Length > 1)
                    _prefixes.Add(name[..^1]);
            }
            else
            {
                _names.Add(name);
            }
        }
    }

    public bool IsBlocked(string headerName) =>
        _names.Contains(headerName)
        || _prefixes.Exists(prefix => headerName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

public static class ProxyResponseHeaderTransforms
{
    private const string SnapshotKey = "Bff.Proxy.BlockedResponseHeadersSnapshot";

    // YARP appends the backend's headers to whatever is already on HttpContext.Response, and the BFF itself may
    // have set blocked names before the proxy runs (CsrfCookieMiddleware's Set-Cookie, for one). Snapshot those
    // first, so the response transform can drop every blocked header and put back only the BFF's own values.
    // Headers written later in Response.OnStarting (the CORS policy, a renewed session cookie) are not affected.
    public static TransformBuilderContext AddResponseHeaderRestriction(
        this TransformBuilderContext builderContext, BlockedResponseHeaders blocked)
    {
        builderContext.AddRequestTransform(transformContext =>
        {
            List<KeyValuePair<string, StringValues>>? snapshot = null;
            foreach (var header in transformContext.HttpContext.Response.Headers)
            {
                if (blocked.IsBlocked(header.Key))
                    (snapshot ??= []).Add(header);
            }

            if (snapshot is not null)
                transformContext.HttpContext.Items[SnapshotKey] = snapshot;

            return ValueTask.CompletedTask;
        });

        builderContext.AddResponseTransform(transformContext =>
        {
            var headers = transformContext.HttpContext.Response.Headers;
            foreach (var name in headers.Keys.Where(blocked.IsBlocked).ToList())
                headers.Remove(name);

            if (transformContext.HttpContext.Items[SnapshotKey] is List<KeyValuePair<string, StringValues>> snapshot)
            {
                foreach (var (name, value) in snapshot)
                    headers[name] = value;
            }

            return ValueTask.CompletedTask;
        });

        return builderContext;
    }
}
