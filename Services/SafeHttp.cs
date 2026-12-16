using System.Net;
using System.Text;

namespace Webezida.Services;

/// <summary>SSRF-safe HTTP guard: only http/https, blocks private/loopback/link-local hosts, enforces size+timeout.</summary>
public static class SafeHttp
{
    public static bool IsUrlAllowed(string? url, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(url)) { reason = "empty url"; return false; }
        if (url.Length > 2048) { reason = "url too long"; return false; }
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u))
        { reason = "invalid url"; return false; }
        if (u.Scheme is not ("http" or "https")) { reason = "scheme not allowed"; return false; }
        var host = u.Host.ToLowerInvariant();
        if (host is "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".internal"))
        { reason = "private host"; return false; }
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsPrivateIp(ip)) { reason = "private ip"; return false; }
        }
        // block cloud metadata + common private suffixes
        if (host == "169.254.169.254" || host == "metadata.google.internal")
        { reason = "metadata host"; return false; }
        if (u.Port is not (80 or 443) && !(u.Scheme == "http" && u.Port == 80) && !(u.Scheme == "https" && u.Port == 443))
        {
            // allow explicit ports only in 80/443/8080/8000 range to avoid port scanning; block others
            if (u.Port is < 1 or > 65535 || (u.Port is not 80 and not 443 and not 8080 and not 8000))
            { reason = "port not allowed"; return false; }
        }
        return true;
    }

    public static async Task<bool> IsHostPrivateAsync(string host)
    {
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host);
            return addrs.Any(IsPrivateIp);
        }
        catch { return true; } // fail closed on DNS errors for article fetch; RSS fetch logs error
    }

    public static async Task<byte[]?> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var body = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var buffer = new byte[81_920];
        while (true)
        {
            var remaining = maxBytes - body.Length;
            var readSize = (int)Math.Min(buffer.Length, remaining + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, readSize), ct);
            if (read == 0) return body.ToArray();
            if (body.Length + read > maxBytes) return null;
            body.Write(buffer, 0, read);
        }
    }

    public static string DecodeText(byte[] bytes, string? charset)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { encoding = Encoding.GetEncoding(charset.Trim().Trim('"')); }
            catch (ArgumentException) { }
        }
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool IsPrivateIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return IsPrivateIp(ip.MapToIPv4());
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            // Unroutable/private/special-use ranges. These addresses must never be reachable
            // through an externally supplied URL (SSRF protection).
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 0 || b[0] == 127) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true; // IETF protocol assignments
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true; // TEST-NET-1
            if (b[0] == 198 && b[1] >= 18 && b[1] <= 19) return true; // benchmarking
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true; // TEST-NET-2
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true; // TEST-NET-3
            if (b[0] >= 224) return true; // multicast and reserved
        }
        else
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            if ((b[0] & 0xFE) == 0xFC || b[0] == 0xFE) return true;
            if (b.All(x => x == 0)) return true;
        }
        return false;
    }
}
