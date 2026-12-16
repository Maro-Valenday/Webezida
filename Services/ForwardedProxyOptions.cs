using Microsoft.AspNetCore.HttpOverrides;

namespace Webezida.Services;

/// <summary>
/// Reverse-proxy configuration, applied before anything else in the request pipeline.
///
/// The engine is designed to run behind nginx/Caddy/Traefik on a VPS. Without
/// <c>UseForwardedHeaders</c> the app believes every request arrived over plain HTTP on its own
/// container port, which produces wrong absolute URLs, the wrong scheme in redirects, and a cookie
/// <c>Secure</c> policy decided by the wrong hop.
///
/// SECURITY: forwarded headers are attacker-controlled. ASP.NET Core therefore ignores them unless
/// the sending peer is a known proxy, and that is preserved here on purpose - both known-proxy lists
/// are cleared and only what the operator explicitly declares is trusted. The default is "trust
/// nobody", which degrades to today's behaviour, rather than the common
/// <c>KnownNetworks.Clear(); ForwardedHeaders = All</c> mistake that lets any client forge
/// <c>X-Forwarded-For</c>.
///
/// Configuration:
/// <list type="bullet">
///   <item><c>Proxy:KnownProxies</c>  - proxy IP addresses, comma/semicolon separated or a JSON array.</item>
///   <item><c>Proxy:KnownNetworks</c> - proxy networks in CIDR, e.g. <c>172.16.0.0/12</c>.</item>
///   <item><c>Proxy:ForwardLimit</c>  - how many proxy hops to trust, default 1.</item>
/// </list>
/// Environment equivalents: <c>Proxy__KnownProxies</c>, <c>Proxy__KnownNetworks</c>,
/// <c>Proxy__ForwardLimit</c>.
/// </summary>
public static class ForwardedProxyOptions
{
    public const string SectionName = "Proxy";

    public static void Configure(ForwardedHeadersOptions options, IConfiguration cfg, ILogger log)
    {
        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor |
            ForwardedHeaders.XForwardedProto |
            ForwardedHeaders.XForwardedHost;

        var limit = cfg.GetValue<int?>("Proxy:ForwardLimit");
        options.ForwardLimit = limit is > 0 ? limit.Value : 1;

        // Trust nobody by default. Populated only from explicit configuration.
        options.KnownProxies.Clear();
        options.KnownNetworks.Clear();

        foreach (var value in ReadList(cfg, "Proxy:KnownProxies"))
        {
            if (System.Net.IPAddress.TryParse(value, out var address)) options.KnownProxies.Add(address);
            else log.LogWarning("Proxy:KnownProxies entry '{Value}' is not an IP address; ignored", value);
        }

        foreach (var value in ReadList(cfg, "Proxy:KnownNetworks"))
        {
            if (TryParseNetwork(value, out var network)) options.KnownNetworks.Add(network);
            else log.LogWarning("Proxy:KnownNetworks entry '{Value}' is not a CIDR network; ignored", value);
        }

        if (options.KnownProxies.Count == 0 && options.KnownNetworks.Count == 0)
            log.LogInformation(
                "No reverse proxy is trusted (Proxy:KnownProxies / Proxy:KnownNetworks are empty). " +
                "Forwarded headers are ignored, which is correct for a directly exposed instance. " +
                "Set Proxy__KnownProxies or Proxy__KnownNetworks when running behind nginx/Caddy.");
        else
            log.LogInformation(
                "Trusting forwarded headers from {Proxies} proxy address(es) and {Networks} network(s), forward limit {Limit}.",
                options.KnownProxies.Count, options.KnownNetworks.Count, options.ForwardLimit);
    }

    /// <summary>Parses CIDR into the framework's network type. Returns false on anything malformed.</summary>
    private static bool TryParseNetwork(string value, out Microsoft.AspNetCore.HttpOverrides.IPNetwork network)
    {
        network = default!;
        var parts = value.Split('/', 2);
        if (parts.Length != 2) return false;
        if (!System.Net.IPAddress.TryParse(parts[0], out var address)) return false;
        if (!int.TryParse(parts[1], out var prefixLength)) return false;
        try
        {
            network = new Microsoft.AspNetCore.HttpOverrides.IPNetwork(address, prefixLength);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Reads a list setting in BOTH shapes an operator is likely to use: a JSON array in
    /// appsettings.json, and a comma/semicolon separated scalar in an environment variable.
    /// </summary>
    internal static List<string> ReadList(IConfiguration cfg, string key)
    {
        var values = new List<string>();

        foreach (var child in cfg.GetSection(key).GetChildren())
            if (!string.IsNullOrWhiteSpace(child.Value)) values.Add(child.Value.Trim());

        if (values.Count > 0) return values;

        var raw = cfg[key];
        if (string.IsNullOrWhiteSpace(raw)) return values;

        foreach (var part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (part.Trim().Length > 0) values.Add(part.Trim());

        return values;
    }
}
