using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Extract verifiable facts: numbers, versions, names, dates — max N short bullets.</summary>
public static class FactExtractor
{
    /// <summary>Site furniture and promo lines. They carry no verifiable claim about the event, and
    /// feeding them to the model as "ПРОВЕРЕННЫЕ ФАКТЫ" only invites it to copy the noise
    /// ("Keep up to date with the most important stories...", "Subscribe to our newsletter").</summary>
    private static readonly string[] JunkPhrases =
    [
        "keep up to date", "keep up-to-date", "sign up", "signing up", "subscribe", "subscription",
        "newsletter", "unsubscri", "follow us", "follow our", "read more", "read more stories",
        "more stories", "related stories", "all the news", "check out our", "check out the",
        "our friends at", "sponsored", "affiliate", "advertisement", "best deals", "top deals",
        "discount code", "promo code", "giveaway", "give away", "click here", "shop now",
        "copyright", "all rights reserved", "terms of service", "privacy policy",
        "you can support", "support our journalism", "tip us off", "contact us",
        "подписывайтесь", "подпишитесь", "наш канал", "наш telegram", "подпишись",
        "читайте также", "также читайте", "все новости", "подписывайтесь на", "нажмите сюда",
        "реклама", "партнёрский материал", "эксклюзив для", "промокод", "скидка по",
        "смотрите также", "в нашем магазине", "загляните в", "поддержите нас"
    ];

    /// <summary>Author/author-bio chatter. Present in the extracted text, never a fact about the news.
    /// The second group is a real person's CV ("Between 2013 and 2022 Rick was games editor of
    /// Custom PC", "He's been writing with several tech publications since 2021") — it survived the
    /// plain word list and ended up quoted to the model as provenance for a hardware story.</summary>
    private static readonly string[] BioPhrases =
    [
        "has been thinking about", "bothering anyone", "since he booted up", "since she booted up",
        "he is obsessed with", "she is obsessed with", "he is a writer", "she is a writer",
        "our writer", "our author", "wrote this article", "this article was written",
        "when he's not", "when she's not", "when he is not", "when she is not",
        "you can find him", "you can find her", "you'll find him", "you'll find her",
        "the author of", "written by", "reporting from", "cover(ed|ing) games for",
        "obses(sed|s) with", "lift(ing)? weights", "on his back porch", "on her back porch",
        "you can follow", "was games editor", "was editor", "is games editor", "editor of",
        "writing with", "writing for", "publications since", "since he has been writing",
        "magazine and associated website", "magazines and associated", "associated website",
        "covers games for", "covering games for", "joined the magazine", "joins the magazine",
        "автор статьи", "наш автор", "наш писатель", "обозреватель", "написал эту статью"
    ];

    /// <summary>"Follow me" furniture and caption verdicts ("Troika Games forever."): an emotion, not
    /// a fact about the world. Patterned rather than listed because the trailing name is arbitrary.</summary>
    private static readonly Regex JunkShape = new(
        @"\bfollow\w*\s+[^.]{0,40}\s+on\s+(bluesky|twitter|x|mastodon|threads|facebook|instagram|tiktok)\b" +
        @"|\b(follow|support|share)\s+us\s+on\b" +
        @"|\b\d?\s*(likes|comments|shares|views)\b\s*[-–:]\s*\d" +
        @"|\b(forever|indeed|period|seriously|unfortunately|thankfully)\s*[.!?]+\s*$" +
        @"|\b(wow|amazing|incredible|unbelievable)\b[.!?]+\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Subjective opinion of the source author ("it doesn't feel like anybody's winning").
    /// Opinion is not provenance: passing it off as a verified fact turns a reaction piece into a
    /// manufactured claim, so it never reaches the "ПРОВЕРЕННЫЕ ФАКТЫ" block.</summary>
    private static readonly string[] OpinionPhrases =
    [
        "it doesn't feel like", "it does not feel like", "feels wrong", "feels like we're",
        "i think", "i believe", "i hope", "i wish", "honestly", "to be honest", "in my opinion",
        "cannot stop thinking", "can't stop thinking", "makes me", "made me", "reminds me",
        "по-моему", "мне кажется", "не могу не", "трудно поверить", "не верится"
    ];

    /// <summary>The source author's own first-person voice. Not a verifiable claim about the event —
    /// and it is exactly the voice the model copies when it invents its own narrator. Editorial
    /// "we/our" is left alone, same rule as the narrator check in <see cref="ContentQualityGate"/>.</summary>
    private static readonly Regex FirstPerson = new(
        @"\b(?:i|i'm|i've|i'll|my|mine|me|myself)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Headings, teasers and fragments without a complete claim.</summary>
    private static readonly Regex NotAClaim = new(
        @"^\s*(by\s|read\s|related\s|also\s|update:|watch:|listen:|photo|image|source:|advertisement)\b|\?\s*$|\b(click|tap|swipe|scroll)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A fact the model may quote needs a whole claim. "Maybe Team Fortress 2." and
    /// "Dota 2 is 1,603 hours …" are the leftovers of a longer sentence; below this many words a
    /// "fact" is a fragment that teaches the model nothing and invites it to invent the rest.</summary>
    private const int MinFactWords = 5;

    private static int WordCount(string s)
    {
        var n = 0;
        foreach (var w in s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (w.Any(char.IsLetterOrDigit)) n++;
        return n;
    }

    /// <summary>Sentence split that respects quotations and brackets. A period ends a sentence only
    /// when it is followed by whitespace and a capital (or a digit that starts a new claim), and
    /// never after a one-letter abbreviation such as "т.е." or inside '…' / "…" / «…».</summary>
    public static List<string> SplitSentences(string text)
    {
        var parts = new List<string>();
        var cur = new System.Text.StringBuilder();
        var quote = '\0';
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                cur.Append(c);
                // A single-quote apostrophe inside a word ("It's") is not the end of the quotation:
                // the closing mark of a real quote is followed by a space or the end of the text.
                if (c == quote && (quote != '\'' || i + 1 >= text.Length || !char.IsLetterOrDigit(text[i + 1])))
                    quote = '\0';
                continue;
            }
            if (c is '"' or '“' or '«')
            {
                quote = c switch { '«' => '»', '“' => '”', _ => c };
                cur.Append(c);
                continue;
            }
            if (c is '”' or '»') { cur.Append(c); continue; }
            // an apostrophe only opens a quote when it does not sit inside a word ("It's", "Dota's")
            if ((c == '\'' || c == '‘') && (i == 0 || !char.IsLetterOrDigit(text[i - 1])))
            {
                quote = '\'';
                cur.Append(c);
                continue;
            }
            if (c == '(' || c == '[') depth++;
            else if (c == ')' || c == ']') depth = Math.Max(0, depth - 1);
            cur.Append(c);
            if (depth != 0) continue;
            if (c is not ('.' or '!' or '?' or '…')) continue;
            if (i + 1 >= text.Length || !char.IsWhiteSpace(text[i + 1])) continue;
            if (c == '.')
            {
                if (IsAbbreviation(text, i)) continue;                       // "т.е." / "U.S."
                var j = i + 1;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j >= text.Length) continue;
                if (char.IsLower(text[j]) || char.IsDigit(text[j])) continue;
            }
            parts.Add(cur.ToString());
            cur.Clear();
        }
        if (cur.Length > 0) parts.Add(cur.ToString());
        return parts;
    }

    /// <summary>Titles that a dot does not end. An initialism carries a dot of its own ("U.S", "т.е",
    /// "e.g") and a bare capital that continues a word is the tail of a model name — but "X/S.",
    /// "RTX 5090." and "PC." DO end a sentence. Treating every capital before the dot as an
    /// abbreviation silently merged two facts into one on live data, so the rule is spelled out
    /// instead of guessed.</summary>
    private static readonly string[] Abbreviations =
        ["e.g", "i.e", "vs", "mr", "mrs", "ms", "dr", "prof", "inc", "ltd", "co", "corp",
         "etc", "approx", "fig", "vol", "jr", "sr", "no", "ст", "т.к", "и.о", "др"];

    private static bool IsAbbreviation(string text, int dot)
    {
        var j = dot - 1;
        while (j >= 0 && (char.IsLetter(text[j]) || text[j] == '.')) j--;
        var token = text[(j + 1)..dot];
        if (token.Length == 0) return false;
        if (token.Contains('.')) return true;                                  // "U.S", "e.g", "т.е"
        if (token.Length == 1 && j >= 0 && (char.IsLetter(text[j]) || text[j] == '.'))
            return true;                                                       // the "S" of "U.S"
        foreach (var a in Abbreviations)
            if (token.Equals(a, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static List<string> Extract(string title, string text, int max = 10)
    {
        var facts = new List<string>();
        var src = ((title ?? "") + ". " + (text ?? "")).Trim();
        if (src.Length == 0) return facts;
        // split sentences, but never inside a quotation: a headline like
        // "…has over 1,600 hours in Dota 2: 'It's not a game made of love. It's a game fuelled by
        // hate'" used to be cut at the period inside the quote, so the board offered the model a
        // sentence that ended mid-thought.
        var sentences = SplitSentences(src)
            .Select(s => s.Trim()).Where(s => s.Length is >= 20 and <= 300 && WordCount(s) >= MinFactWords).ToList();
        // drop site furniture, author bios, opinions and the source author's own narration before ranking
        var usable = sentences.Where(IsUsableFact).ToList();
        // A source made entirely of chatter (an author column) must NOT fall back to raw sentences:
        // the old fallback fed "You can follow Ted on Bluesky." to the model as a verified fact.
        // Only sentences with a figure/quote/product name are read out of such a source.
        if (usable.Count == 0) usable = Strong(sentences);
        // priority: sentences with numbers/versions/quotes/names
        int Score(string s)
        {
            int sc = 0;
            if (Regex.IsMatch(s, @"\d")) sc += 3;
            if (Regex.IsMatch(s, @"v?\d+\.\d+|RTX|Ryzen|Core i\d|PlayStation|Xbox|Steam", RegexOptions.IgnoreCase)) sc += 3;
            if (Regex.IsMatch(s, @"%|\$|€|₽|млн|млрд|million|billion|fps|гб|gb|тб|tb", RegexOptions.IgnoreCase)) sc += 2;
            if (s.Contains('"') || s.Contains('«')) sc += 2;
            if (s.Length is >= 40 and <= 200) sc += 1;
            return sc;
        }
        foreach (var s in usable.OrderByDescending(Score).Take(max))
            facts.Add(s);
        return facts;
    }

    /// <summary>Evidential markers strong enough to read a fact out of a sentence that is otherwise
    /// editorial. A figure, a quotation, a product/standard name or a unit of measure. Anything
    /// weaker (a capitalised word, a bare opinion) is a guess: nearly every English sentence has a
    /// capitalised word, so using it as evidence kept the site furniture on the board.</summary>
    private static readonly Regex StrongMarker = new(
        @"\d" +
        @"|v?\d+\.\d+" +
        @"|RTX|Ryzen|Core\s*i\d|Threadripper|GeForce|Radeon|PlayStation|Xbox|Steam|DLSS|FSR|XeSS|TAAX" +
        @"|%|Hz|kHz|MHz|GHz|GDDR|VRAM|ФПС|fps|млн|млрд|тыс",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Hard block: the sentence is about the website or about the author, never about the
    /// event. No evidential marker can buy it back — "3400 likes - 212" carries digits and is still
    /// social proof furniture.</summary>
    private static bool SiteFurniture(string t)
    {
        if (NotAClaim.IsMatch(t) || JunkShape.IsMatch(t)) return true;
        var low = t.ToLowerInvariant();
        foreach (var p in JunkPhrases)
            if (low.Contains(p, StringComparison.Ordinal)) return true;
        foreach (var p in BioPhrases)
            if (low.Contains(p, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Soft block: an opinion or the source author's own narration. A sentence in this
    /// voice may still state a fact, so <see cref="Strong"/> re-admits it when a figure or a quote
    /// is present — but <see cref="Extract"/> never offers it to the model unprompted.</summary>
    private static bool Subjective(string t)
    {
        var low = t.ToLowerInvariant();
        foreach (var p in OpinionPhrases)
            if (low.Contains(p, StringComparison.Ordinal)) return true;
        return FirstPerson.IsMatch(t);
    }

    /// <summary>Last resort when every sentence looked like chatter: keep only sentences that are
    /// not site furniture AND carry a strong evidential marker. If none qualify, the source honestly
    /// has no facts. The old fallback (any capitalised word) kept 7 of 7 junk sentences, which is how
    /// "You can follow Ted on Bluesky." reached the model as a verified fact.</summary>
    private static List<string> Strong(List<string> sentences) =>
        sentences.Where(s =>
        {
            var t = s.Trim();
            return !SiteFurniture(t) && StrongMarker.IsMatch(t);
        }).ToList();

    /// <summary>True when a sentence states something about the world, not about the website or its author.</summary>
    public static bool IsUsableFact(string s)
    {
        var t = (s ?? "").Trim();
        if (t.Length == 0) return false;
        if (SiteFurniture(t)) return false;
        if (Subjective(t)) return false;
        return true;
    }
}
