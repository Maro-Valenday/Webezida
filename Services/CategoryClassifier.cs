using Webezida.Models;

namespace Webezida.Services;

public static class CategoryClassifier
{
    public sealed record Classification(string Category, int Score, double Confidence, string Reason,
        IReadOnlyList<string> MatchedRules);

    private static readonly (string cat, string[] keys)[] Rules =
    [
        ("ai", ["artificial intelligence", "нейросет", "ии ", " ии", "machine learning", "машинное обучение", "llm", "gpt", "chatgpt", "midjourney", "stable diffusion", "openai", "anthropic", "generative ai", "генеративн"]),
        ("hardware", ["nvidia", "geforce", "rtx", "radeon", "amd ryzen", "intel core", "процессор", "видеокарта", "gpu", "cpu", "ssd", "ddr5", "материнск", "benchmark", "чип", "semiconductor", "полупроводник", "apple silicon", "m3", "m4", "snapdragon", "игровое железо"]),
        ("games", ["игра", "game", "gaming", "гейм", "playstation", "xbox", "nintendo", "steam", "gta", "patch", "патч", "релиз", "dlc", "trailer", "трейлер", "геймплей", "gameplay", "шутер", "rpg", "remake", "ремейк", "valve", "ubisoft", "cd projekt", "fromsoftware", "elden ring", "minecraft", "fortnite", "counter-strike", "dota"]),
        ("software", ["windows", "linux", "android", "ios", "update", "обновление", "версия", "version", "драйвер", "driver", "directx", "vulkan", "unity", "unreal engine", "бета", "beta", "софт", "приложение"]),
        ("tech", ["tech", "технолог", "gadget", "гаджет", "смартфон", "smartphone", "review", "обзор", "выставка", "ces", "computex", "стартап", "startup", "кибербезопас", "cybersecurity", "интернет", "5g", "робот"]),
    ];

    public static string Classify(string title, string text, string sourceHint) =>
        ClassifyDetailed(title, text, sourceHint).Category;

    /// <summary>Returns the category plus the deterministic evidence used to choose it. The
    /// confidence is a bounded rule score, not a model probability.</summary>
    public static Classification ClassifyDetailed(string title, string text, string sourceHint)
    {
        var hay = ((title ?? "") + " " + (text ?? "")).ToLowerInvariant();
        var scores = new Dictionary<string, int>();
        var matches = new Dictionary<string, List<string>>();
        foreach (var (cat, keys) in Rules)
        {
            int s = 0;
            foreach (var k in keys)
            {
                if (!hay.Contains(k)) continue;
                s += k.Length >= 6 ? 2 : 1;
                if (!matches.TryGetValue(cat, out var list)) matches[cat] = list = [];
                list.Add(k);
            }
            if (s > 0) scores[cat] = s;
        }
        if (scores.Count == 0)
        {
            var hint = NewsCategories.Normalize(sourceHint);
            if (hint != "other")
                return new Classification(hint, 0, 0.5, $"source hint: {hint}", []);
            var heuristic = Heuristic(title ?? "", text ?? "");
            return heuristic == "other"
                ? new Classification("other", 0, 0, "no keyword or source-hint match", [])
                : new Classification(heuristic, 1, 0.25, $"heuristic fallback: {heuristic}", []);
        }
        var best = scores.OrderByDescending(x => x.Value).First();
        // tie-break: games > hardware > ai > software > tech
        var total = scores.Values.Sum();
        var confidence = total <= 0 ? 0 : Math.Round(Math.Clamp((double)best.Value / total, 0, 1), 3);
        var matched = matches.TryGetValue(best.Key, out var selected) ? selected : [];
        var reason = $"keyword rules: {string.Join(", ", matched)}; score={best.Value}";
        if (scores.Count > 1) reason += $"; candidates={string.Join(", ", scores.OrderByDescending(x => x.Value).Select(x => $"{x.Key}:{x.Value}"))}";
        return new Classification(best.Key, best.Value, confidence, reason, matched);
    }

    private static string Heuristic(string title, string text)
    {
        var hay = ((title ?? "") + " " + (text ?? "")).ToLowerInvariant();
        if (hay.Contains("игр") || hay.Contains("game") || hay.Contains("play")) return "games";
        if (hay.Contains("rtx") || hay.Contains("ryzen") || hay.Contains("intel") || hay.Contains("nvidia")) return "hardware";
        return "other";
    }
}
