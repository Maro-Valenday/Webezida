namespace Webezida.Services;

/// <summary>Per-site extraction overrides. Applied before the generic path; unknown hosts use the default
/// strategy (empty overrides = generic behavior). Selectors are best-effort: misses fall back to generic roots.</summary>
public interface IArticleStrategy
{
    bool AppliesTo(Uri uri);
    string[] RemoveSelectors();
    string[] ContentRoots();
}

public sealed class DefaultArticleStrategy : IArticleStrategy
{
    public bool AppliesTo(Uri uri) => true;
    public string[] RemoveSelectors() => [];
    public string[] ContentRoots() => [];
}

/// <summary>The Hacker News: article body lives in the theme content container; reader comments must go.</summary>
public sealed class TheHackerNewsStrategy : IArticleStrategy
{
    public bool AppliesTo(Uri uri) => uri.Host.Contains("thehackernews.com", StringComparison.OrdinalIgnoreCase);
    public string[] RemoveSelectors() => ["//*[contains(@class,'comment')]", "//*[contains(@id,'comment')]"];
    public string[] ContentRoots() => ["//*[contains(@class,'td-post-content')]", "//article"];
}

/// <summary>StopGame: news body container override.</summary>
public sealed class StopGameStrategy : IArticleStrategy
{
    public bool AppliesTo(Uri uri) => uri.Host.Contains("stopgame.ru", StringComparison.OrdinalIgnoreCase);
    public string[] RemoveSelectors() => [];
    public string[] ContentRoots() => ["//*[contains(@class,'article__body')]", "//article"];
}

/// <summary>3DNews: news body container override.</summary>
public sealed class D3NewsStrategy : IArticleStrategy
{
    public bool AppliesTo(Uri uri) => uri.Host.Contains("3dnews.ru", StringComparison.OrdinalIgnoreCase);
    public string[] RemoveSelectors() => [];
    public string[] ContentRoots() => ["//*[contains(@class,'news-content')]", "//*[contains(@class,'js-mediator-article')]", "//article"];
}

public static class ArticleStrategyRegistry
{
    private static readonly IArticleStrategy[] Strategies =
    [
        new TheHackerNewsStrategy(),
        new StopGameStrategy(),
        new D3NewsStrategy(),
    ];

    public static IArticleStrategy For(Uri uri)
    {
        foreach (var s in Strategies)
        {
            try { if (s.AppliesTo(uri)) return s; } catch { /* never break extraction */ }
        }
        return new DefaultArticleStrategy();
    }
}
