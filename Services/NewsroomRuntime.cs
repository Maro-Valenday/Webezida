namespace Webezida.Services;

/// <summary>
/// Resolves the explicit newsroom execution mode. Existing deployments remain fail-closed and
/// deterministic until the operator opts in to a configured local/OpenAI-compatible agent.
/// The opt-in deliberately has precedence over the historical deterministic switches so old
/// environment files do not make the new adapter appear connected while silently bypassing it.
/// </summary>
public static class NewsroomRuntime
{
    public const string LocalAgentEnabledKey = "Newsroom:LocalAgentEnabled";
    public const string DeterministicOnlyKey = "Newsroom:DeterministicOnly";

    public static bool LocalAgentEnabled(IConfiguration configuration) =>
        configuration.GetValue(LocalAgentEnabledKey, false);

    public static bool DeterministicOnly(IConfiguration configuration)
    {
        if (LocalAgentEnabled(configuration)) return false;
        var explicitMode = configuration.GetValue<bool?>(DeterministicOnlyKey);
        if (explicitMode.HasValue) return explicitMode.Value;
        return configuration.GetValue("DeterministicOnly", false)
            || configuration.GetValue("Pipeline:DeterministicOnly", false)
            || configuration.GetValue("Collector:DeterministicOnly", false);
    }

    /// <summary>
    /// Applies the explicit newsroom agent override to the existing gateway options. Keeping this
    /// in one place prevents the admin probe from talking to one endpoint while the collector talks
    /// to another one. The historical LlmGateway section remains the fallback for deployments that
    /// do not opt into the newsroom agent.
    /// </summary>
    public static void ApplyAgentOverrides(OmniRouteOptions options, IConfiguration configuration)
    {
        if (!LocalAgentEnabled(configuration)) return;
        var baseUrl = configuration["Newsroom:AgentBaseUrl"]?.Trim();
        if (!string.IsNullOrWhiteSpace(baseUrl)) options.BaseUrl = baseUrl.TrimEnd('/');
        var model = configuration["Newsroom:AgentModel"]?.Trim();
        if (!string.IsNullOrWhiteSpace(model)) options.Model = model;
        options.TimeoutSeconds = Math.Clamp(
            configuration.GetValue("Newsroom:AgentTimeoutSeconds", options.TimeoutSeconds), 5, 600);
    }
}
