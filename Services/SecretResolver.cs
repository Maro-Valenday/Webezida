namespace Webezida.Services;

/// <summary>
/// Reads an API key from configuration first and from the environment second.
///
/// Configuration wins because the default ASP.NET Core configuration already maps
/// <c>LlmGateway__ApiKey</c> onto <c>LlmGateway:ApiKey</c>; the flat environment names are a
/// fallback for hosts that inject secrets as <c>LLM_API_KEY</c> and cannot shape a double-underscore
/// name (systemd <c>EnvironmentFile</c>, some CI secret stores, the OpenRouter convention that was
/// already in use here).
///
/// No secret is ever returned from a file committed to the tree: every key in appsettings.json is an
/// empty string, so an unset key means "unset", never "fall back to a shipped default".
/// </summary>
public static class SecretResolver
{
    /// <summary>First non-empty value among the configuration path and the given environment variables.</summary>
    public static string Read(IConfiguration cfg, string configPath, params string[] envVars)
    {
        var configured = (cfg[configPath] ?? "").Trim();
        if (configured.Length > 0) return configured;

        foreach (var name in envVars)
        {
            var value = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
            if (value.Length > 0) return value;
        }

        return "";
    }

    public static bool HasKey(IConfiguration cfg, string configPath, params string[] envVars) =>
        Read(cfg, configPath, envVars).Length > 0;
}
