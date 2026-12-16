using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>
/// Builds the deterministic, source-only publication form. It never translates, paraphrases or
/// invents material: the source sentences are selected, cleaned and grouped into readable
/// paragraphs. A short source therefore produces a short reviewable item instead of padded prose.
/// </summary>
public sealed record DeterministicArticle(
    string Lead,
    string Summary,
    string Body,
    IReadOnlyList<string> Sentences);

public static class DeterministicArticleComposer
{
    public const int MaxArticleWords = 1000;
    private const int MaxArticleChars = 14000;

    public static DeterministicArticle Build(string title, string source)
    {
        var clean = TextUtil.StripHtml(source).Trim();
        if (clean.Length < 40) throw new InvalidOperationException("deterministic-only: extracted source content is incomplete");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sentences = FactExtractor.SplitSentences(clean)
            .Select(Normalize)
            .Where(x => x.Length >= 20)
            .Where(x => seen.Add(NormalizeForComparison(x)))
            .ToList();
        if (sentences.Count == 0)
            throw new InvalidOperationException("deterministic-only: source contains no complete sentences");

        var selected = new List<string>();
        var words = 0;
        var chars = 0;
        foreach (var sentence in sentences)
        {
            if (!FactExtractor.IsUsableFact(sentence) || NewsPublicationText.ContainsScaffolding(sentence)) continue;
            // Never cut a quotation, number, condition or sentence to satisfy a size target.
            var nextWords = sentence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words + nextWords > MaxArticleWords || chars + sentence.Length > MaxArticleChars) break;
            selected.Add(sentence);
            words += nextWords;
            chars += sentence.Length;
        }
        if (selected.Count < 2)
            throw new InvalidOperationException("deterministic-only: insufficient usable source sentences for an article");
        var leadIndex = selected.FindIndex(x => x.Length <= ContentQualityGate.MaxLeadChars
            && TextUtil.TitleSimilarity(title, x) < ContentQualityGate.MaxLeadTitleSimilarity);
        if (leadIndex < 0)
            throw new InvalidOperationException("deterministic-only: no complete source sentence suitable for a lead");
        var lead = selected[leadIndex];
        var body = string.Join("\n\n", Group(selected.Where((_, i) => i != leadIndex).ToArray()));
        var summary = lead;
        return new DeterministicArticle(lead, summary, body, selected);
    }

    private static IEnumerable<string> Group(IReadOnlyList<string> sentences)
    {
        for (var i = 0; i < sentences.Count; i += 3)
            yield return string.Join(" ", sentences.Skip(i).Take(3));
    }

    private static string Normalize(string value)
    {
        value = value.Trim();
        // Preserve all source words and numbers while removing the site's repeated promotional
        // exclamation punctuation. This is deterministic copy editing, not a rewritten claim.
        value = Regex.Replace(value, @"!+", ".");
        value = Regex.Replace(value, @"([.!?])\1+", "$1");
        return Regex.Replace(value, @"\s+", " ");
    }

    private static string NormalizeForComparison(string value) =>
        Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

}
