using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>One diagnostic record of what actually went to the LLM (spec section 3):
/// sourceChars, factsChars, promptChars, systemChars, finalInputChars, budget, model.</summary>
public sealed record PromptBudgetReport(
    string Operation,
    string Model,
    int SystemChars,
    int UserChars,
    int SourceChars,
    int FactsChars,
    int Budget,
    int HardMax,
    int FinalInputChars,
    bool Compacted,
    bool Sent,
    string? Note)
{
    public override string ToString() =>
        $"op={Operation} model={Model} sourceChars={SourceChars} factsChars={FactsChars} " +
        $"promptChars={UserChars} systemChars={SystemChars} finalInputChars={FinalInputChars} " +
        $"budget={Budget} hardMax={HardMax} compacted={(Compacted ? "yes" : "no")} sent={(Sent ? "yes" : "no")}";
}

public interface IPromptBudgetService
{
    /// <summary>Soft budget for the WHOLE request (system + user). Default 5000.</summary>
    int BudgetChars { get; }
    /// <summary>Hard ceiling that must never be crossed (upstream rejects at 6000). Default 6000.</summary>
    int HardMaxChars { get; }

    /// <summary>Compacts the user message until system+user fits the budget. Never returns
    /// something that still exceeds <see cref="HardMaxChars"/> unless <paramref name="allowOverBudget"/>
    /// is true; callers must check <c>Fits</c> before sending.</summary>
    (string System, string User, PromptBudgetReport Report) Fit(
        string? system, string user, string model,
        int? targetBudget = null, string operation = "chat", int sourceChars = 0, int factsChars = 0);

    /// <summary>Budget for a single user message when the system prompt is already accounted for.</summary>
    int MaxUserChars(string? system, int reserve = 200);

    PromptBudgetReport? LastReport { get; }
    IReadOnlyList<PromptBudgetReport> Recent { get; }
    void Record(PromptBudgetReport report);
}

/// <summary>Central prompt-budget enforcement (spec sections 1, 3, 4).
///
/// The upstream free gateway rejects anything at/over 6000 characters of input, so the budget is
/// enforced in ONE place: every chat completion passes through <see cref="Fit"/> before the HTTP call.
/// The compaction is structural, not a blind <c>Substring</c>: instruction lines, labels, JSON shape and
/// the verified-facts block are preserved; only free-form prose blocks are shortened, longest first,
/// paragraph by paragraph. Registered as a singleton so the Admin panel can display the last report.</summary>
public sealed class PromptBudgetService : IPromptBudgetService
{
    private const int DefaultBudget = 5999;
    private const int DefaultHardMax = 6000;

    private readonly ILogger<PromptBudgetService> _log;
    private readonly object _gate = new();
    private readonly Queue<PromptBudgetReport> _recent = new();
    private PromptBudgetReport? _last;

    public PromptBudgetService(IConfiguration cfg, ILogger<PromptBudgetService> log)
    {
        _log = log;
        var sec = cfg.GetSection("LlmGateway");
        // Hard max first: the soft budget may never reach it, because a request of exactly
        // HardMaxChars is refused (the upstream rejects anything at/over 6000 characters).
        HardMaxChars = Math.Clamp(sec.GetValue<int?>("PromptHardMaxChars") ?? DefaultHardMax, 1000, 20000);
        BudgetChars = Math.Clamp(sec.GetValue<int?>("PromptBudgetChars") ?? DefaultBudget, 800, HardMaxChars - 1);
    }

    public int BudgetChars { get; }
    public int HardMaxChars { get; }

    public int MaxUserChars(string? system, int reserve = 200)
        => Math.Max(300, BudgetChars - (system?.Length ?? 0) - Math.Clamp(reserve, 0, 800));

    public PromptBudgetReport? LastReport
    {
        get { lock (_gate) return _last; }
    }

    public IReadOnlyList<PromptBudgetReport> Recent
    {
        get { lock (_gate) return _recent.ToList(); }
    }

    public void Record(PromptBudgetReport report)
    {
        lock (_gate)
        {
            _last = report;
            _recent.Enqueue(report);
            while (_recent.Count > 25) _recent.Dequeue();
        }
        _log.LogInformation("prompt-budget {Report}", report.ToString());
    }

    public (string System, string User, PromptBudgetReport Report) Fit(
        string? system, string user, string model,
        int? targetBudget = null, string operation = "chat", int sourceChars = 0, int factsChars = 0)
    {
        system ??= "";
        user ??= "";
        var budget = Math.Clamp(targetBudget ?? BudgetChars, 600, HardMaxChars);
        var sysLen = system.Length;
        var compacted = false;

        if (sysLen + user.Length > budget)
        {
            user = Compact(user, Math.Max(300, budget - sysLen));
            compacted = true;
        }

        // Last resort: shrink the system prompt too (it is ours, not the source's).
        if (sysLen + user.Length > budget && system.Length > 400)
        {
            var keep = Math.Max(200, budget - user.Length - 50);
            system = TextUtil.Truncate(system, keep);
            sysLen = system.Length;
            compacted = true;
        }

        var finalChars = sysLen + user.Length;
        var fits = finalChars < HardMaxChars;
        var report = new PromptBudgetReport(operation, model, sysLen, user.Length, sourceChars, factsChars,
            budget, HardMaxChars, finalChars, compacted, fits, fits ? null : "over hard max");
        Record(report);
        return (system, user, report);
    }

    /// <summary>Structural compaction. Keeps short structural lines (labels, instructions, JSON shape,
    /// facts) and shortens free-form prose blocks, longest block first, cutting at paragraph borders.</summary>
    internal static string Compact(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;

        var lines = text.Replace("\r\n", "\n").Split('\n');
        // A "block" = a run of consecutive long prose lines; short lines are structural and always kept.
        var blocks = new List<(int Start, int Length)>();
        var i = 0;
        while (i < lines.Length)
        {
            if (lines[i].Trim().Length >= 70)
            {
                var start = i;
                while (i < lines.Length && lines[i].Trim().Length >= 70) i++;
                blocks.Add((start, i - start));
            }
            else i++;
        }

        var working = (string[])lines.Clone();
        var total = text.Length;

        foreach (var (start, len) in blocks.OrderByDescending(b => b.Length))
        {
            if (total <= maxChars) break;
            // shrink this block paragraph by paragraph
            var need = total - maxChars;
            for (var p = start; p < start + len && total > maxChars; p++)
            {
                var cur = working[p];
                if (cur.Length <= 40) continue;
                var allowed = Math.Max(40, cur.Length - need);
                if (allowed >= cur.Length) continue;
                var cut = allowed;
                var lastBreak = cur.LastIndexOfAny(new[] { ' ', '.', ',', ';', ':', '—', '-' }, allowed);
                if (lastBreak > 40) cut = lastBreak;
                working[p] = cur[..cut].TrimEnd() + " …";
                total += working[p].Length - cur.Length;
                need = total - maxChars;
            }
            if (total <= maxChars) break;
        }

        var result = string.Join("\n", working);
        if (result.Length > maxChars)
        {
            // every prose block is already minimal: drop whole blocks, longest first
            foreach (var (start, len) in blocks.OrderByDescending(b => b.Length))
            {
                if (result.Length <= maxChars) break;
                for (var p = start; p < start + len; p++) working[p] = "";
                result = string.Join("\n", working.Where(l => l.Length > 0));
            }
        }
        if (result.Length > maxChars) result = TextUtil.Truncate(result, maxChars);
        return Regex.Replace(result, "\n{3,}", "\n\n").Trim();
    }
}
