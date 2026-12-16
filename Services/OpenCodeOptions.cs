namespace Webezida.Services;

/// <summary>Options for the local OpenCode server used as the news editor (TASK.md section 1, 10, 12).</summary>
public sealed class OpenCodeOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 4096;
    public string Model { get; set; } = "opencode/muse-spark-1.3-contributor-free";
    public string Agent { get; set; } = "news_editor";
    public bool AutoStart { get; set; } = true;
    public string ServerPassword { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 180;
    public int PollIntervalMs { get; set; } = 2500;
    public string WorkingDirectory { get; set; } = "";

    public string BaseUrl => $"http://{Host}:{Port}";

    /// <summary>Split "provider/model-id[#variant]" into parts.</summary>
    public (string Provider, string Id, string? Variant) ParseModel()
    {
        var m = (Model ?? "").Trim();
        string? variant = null;
        var hi = m.IndexOf('#');
        if (hi >= 0)
        {
            variant = m[(hi + 1)..].Trim();
            m = m[..hi].Trim();
        }
        if (m.StartsWith("opencode/", StringComparison.OrdinalIgnoreCase))
            m = m["opencode/".Length..];
        var slash = m.IndexOf('/');
        if (slash <= 0) return ("opencode", m, variant);
        return (m[..slash], m[(slash + 1)..], variant);
    }
}
