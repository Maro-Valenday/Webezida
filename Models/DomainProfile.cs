namespace Webezida.Models;

/// <summary>
/// One content domain: the editorial identity, vocabulary and tone the prompt is built from, plus the
/// domain term rules the generation step applies.
///
/// Nothing about a domain is compiled into the service. Adding a vertical is an appsettings.json
/// edit, and a deployment that configures none still starts: the registry falls back to a bare
/// <see cref="DomainProfileRegistry.Fallback"/> that carries no domain vocabulary at all, which is
/// why the service never needs a product name baked in to stay honest.
/// </summary>
public sealed class DomainProfile
{
    /// <summary>Stable slug. Used for lookup, for the "DomainProfiles:BySource" mapping and for the
    /// profile reported in the admin API.</summary>
    public string Id { get; set; } = "";

    public string DisplayName { get; set; } = "";

    /// <summary>Who the editor is for this domain. Appended to the system prompt.</summary>
    public string Identity { get; set; } = "";

    /// <summary>Domain vocabulary the model may use. Names the domain concretely so the draft does
    /// not drift back into generic tech-news register.</summary>
    public string Vocabulary { get; set; } = "";

    /// <summary>Tone rules of the domain (what this audience expects to read).</summary>
    public string Tone { get; set; } = "";

    /// <summary>Product / vehicle / system names that keep their original spelling inside a Russian
    /// draft. Doubles as the worked example in the keep-spelling rule, which is why the rule no
    /// longer carries a hardcoded product name.</summary>
    public string[] KeepSpelling { get; set; } = [];

    /// <summary>Domain furniture that is not a topic: added to the keyword stop list so tags are not
    /// made of the domain's own boilerplate.</summary>
    public string[] StopTerms { get; set; } = [];

    /// <summary>A disabled profile stays in configuration (so it can be switched back on without
    /// retyping it) but is never selected.</summary>
    public bool Enabled { get; set; } = true;
}
