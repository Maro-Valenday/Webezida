using Webezida.Models;

namespace Webezida.Services;

/// <summary>Who is moving the item. The actor decides which table applies.</summary>
public enum NewsStatusActor
{
    /// <summary>The collector / generator. May re-queue and may mark a duplicate, but may never
    /// write a state an operator owns.</summary>
    Pipeline,
    /// <summary>An authenticated admin request.</summary>
    Operator
}

/// <summary>
/// The single authority for <see cref="NewsItem.Status"/>. Every write goes through
/// <see cref="Apply"/>; nothing assigns a status directly.
///
/// Two tables, because the two actors genuinely have different powers:
/// <list type="bullet">
///   <item><b>Pipeline</b> may re-queue an item and may mark it a duplicate, and may move an
///         approved item to <see cref="NewsStatus.Published"/> when the publish path is switched on.
///         It may never write <see cref="NewsStatus.Draft"/>, <see cref="NewsStatus.Published"/>,
///         <see cref="NewsStatus.PublishedManual"/>, <see cref="NewsStatus.Rejected"/> or
///         <see cref="NewsStatus.Duplicate"/> — those are operator states, and an automatic path
///         that could reach them would make "Draft" a decorative value.</item>
///   <item><b>Operator</b> may set any hand-actionable status, except
///         <see cref="NewsStatus.Processing"/> (it means "a generation call is running right now",
///         and faking it makes the row look stuck to RecoverStaleProcessingAsync) and except
///         <see cref="NewsStatus.PublishedManual"/>, which keeps the pre-existing rule that it may
///         only follow Approved or Published.</item>
/// </list>
///
/// A rejected transition is reported, not applied. The API answers 400 with the list of what the
/// operator may do instead; the pipeline logs and leaves the row where it was, because a legal
/// status it cannot reach must not become a reason to drop the material.
/// </summary>
public static class NewsStatusTransitions
{
    /// <summary>Statuses that reached the ready feed. <see cref="NewsStatus.Draft"/> and
    /// <see cref="NewsStatus.Duplicate"/> are deliberately absent: a held-back draft and a stored
    /// duplicate are not publishable material.</summary>
    public static readonly NewsStatus[] Ready =
        [NewsStatus.Generated, NewsStatus.Review, NewsStatus.Approved,
         NewsStatus.Published, NewsStatus.PublishedManual];

    /// <summary>Pipeline targets per source state. Every working row can be re-queued to New, which
    /// is what the generator's rollback has always done and what keeps a regenerate on an approved
    /// item honest instead of impossible. <see cref="NewsStatus.Processing"/> is reachable from
    /// Generated and Approved too: regeneration is a normal operator request, and if those two states
    /// could not enter Processing a failed regeneration would keep its old status and lose the stale-
    /// Processing recovery that the rollback depends on.</summary>
    private static readonly IReadOnlyDictionary<NewsStatus, NewsStatus[]> PipelineTable =
        new Dictionary<NewsStatus, NewsStatus[]>
        {
            [NewsStatus.New] = [NewsStatus.New, NewsStatus.Processing, NewsStatus.Failed,
                NewsStatus.Deferred, NewsStatus.TranslationFailed, NewsStatus.Review,
                NewsStatus.Generated, NewsStatus.Duplicate],
            [NewsStatus.Processing] = [NewsStatus.Processing, NewsStatus.Generated, NewsStatus.Review,
                NewsStatus.Failed, NewsStatus.Deferred, NewsStatus.TranslationFailed,
                NewsStatus.QualityFailed, NewsStatus.New, NewsStatus.Duplicate],
            [NewsStatus.Generated] = [NewsStatus.Generated, NewsStatus.Review, NewsStatus.Published,
                NewsStatus.Processing, NewsStatus.Failed, NewsStatus.Deferred, NewsStatus.TranslationFailed,
                NewsStatus.QualityFailed, NewsStatus.New, NewsStatus.Duplicate],
            [NewsStatus.Review] = [NewsStatus.Review, NewsStatus.Generated, NewsStatus.Published,
                NewsStatus.Processing, NewsStatus.Failed, NewsStatus.Deferred,
                NewsStatus.TranslationFailed, NewsStatus.QualityFailed, NewsStatus.New,
                NewsStatus.Duplicate],
            [NewsStatus.Failed] = [NewsStatus.Failed, NewsStatus.New, NewsStatus.Processing,
                NewsStatus.Review, NewsStatus.Generated, NewsStatus.Deferred, NewsStatus.Duplicate],
            [NewsStatus.Deferred] = [NewsStatus.Deferred, NewsStatus.New, NewsStatus.Processing,
                NewsStatus.Review, NewsStatus.Generated, NewsStatus.Failed, NewsStatus.Duplicate],
            [NewsStatus.TranslationFailed] = [NewsStatus.TranslationFailed, NewsStatus.New,
                NewsStatus.Processing, NewsStatus.Review, NewsStatus.Generated,
                NewsStatus.QualityFailed, NewsStatus.Failed, NewsStatus.Deferred,
                NewsStatus.Duplicate],
            [NewsStatus.QualityFailed] = [NewsStatus.QualityFailed, NewsStatus.New,
                NewsStatus.Processing, NewsStatus.Review, NewsStatus.Generated, NewsStatus.Failed,
                NewsStatus.Deferred, NewsStatus.Duplicate],
            [NewsStatus.Approved] = [NewsStatus.Approved, NewsStatus.Published, NewsStatus.Processing, NewsStatus.New],
            // Operator-owned / terminal: the automatic path never writes these.
            [NewsStatus.Draft] = [],
            [NewsStatus.Duplicate] = [],
            [NewsStatus.Published] = [],
            [NewsStatus.PublishedManual] = [],
            [NewsStatus.Rejected] = [],
        };

    /// <summary>Everything an operator may set by hand, minus <see cref="NewsStatus.Processing"/>.</summary>
    private static readonly NewsStatus[] OperatorTargets =
    [
        NewsStatus.New, NewsStatus.Generated, NewsStatus.Review, NewsStatus.Approved,
        NewsStatus.Rejected, NewsStatus.Draft, NewsStatus.Published, NewsStatus.PublishedManual,
        NewsStatus.Duplicate, NewsStatus.Failed, NewsStatus.Deferred,
        NewsStatus.TranslationFailed, NewsStatus.QualityFailed
    ];

    /// <summary>Statuses the pipeline owns, for the API's diagnostics output.</summary>
    public static bool IsPipelineState(NewsStatus s) => s == NewsStatus.Processing;

    public static IReadOnlyList<NewsStatus> Allowed(NewsStatus from, NewsStatusActor actor) =>
        actor == NewsStatusActor.Pipeline
            ? PipelineTable.TryGetValue(from, out var p) ? p : []
            : OperatorTargets.Where(t => Guard(t, from) || t == from).ToArray();

    /// <summary>Extra, per-target rules the table alone does not express.</summary>
    private static bool Guard(NewsStatus to, NewsStatus from) => to switch
    {
        // "Manual publish confirmed" is an operator claim about something that happened outside
        // this service, so it may only follow a state that asserts the item was ready to go out.
        NewsStatus.PublishedManual => from is NewsStatus.Approved or NewsStatus.Published,
        _ => true
    };

    public static bool Can(NewsStatus from, NewsStatus to, NewsStatusActor actor) =>
        to == from || Allowed(from, actor).Contains(to);

    /// <summary>A message the operator can act on: what was refused, and what is allowed instead.</summary>
    public static string Explain(NewsStatus from, NewsStatus to, NewsStatusActor actor)
    {
        var allowed = Allowed(from, actor).Select(s => s.ToString()).ToArray();
        var who = actor == NewsStatusActor.Operator ? "the operator" : "the pipeline";
        var tail = allowed.Length == 0
            ? $"no status transition is open to {who} from {from}"
            : $"allowed from {from}: {string.Join(", ", allowed)}";
        return $"illegal status transition {from} -> {to} for {who}: {tail}";
    }

    /// <summary>
    /// Writes the status of a row that does not exist in the database yet. Creation is not a
    /// transition — there is no previous state to check against the table — but it is still done
    /// through this type on purpose: it is the only way every row gets a non-empty
    /// <see cref="NewsItem.StatusActor"/>/<see cref="NewsItem.StatusReason"/> from its very first
    /// moment, and it removes the last reason for a caller to assign
    /// <c>NewsItem.Status</c> directly.
    ///
    /// <paramref name="initial"/> is deliberately not validated: a brand-new row has no history, and
    /// refusing "a new row starts as New" would be inventing a state machine for the empty case.
    /// Every subsequent move on that row goes through <see cref="Apply"/>.
    /// </summary>
    public static void Created(NewsItem item, NewsStatus initial, NewsStatusActor actor, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.Status = initial;
        item.StatusActor = actor == NewsStatusActor.Operator ? "operator" : "pipeline";
        item.StatusReason = TextUtil.Truncate(reason ?? $"created as {initial}", 500);
    }

    /// <summary>
    /// Moves the item to <paramref name="to"/> if the actor is allowed to, and records who moved it
    /// and why. Returns false with a populated <paramref name="error"/> for an illegal move; the
    /// item is left untouched in that case.
    /// </summary>
    public static bool Apply(NewsItem item, NewsStatus to, NewsStatusActor actor,
        out string error, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        error = "";
        var from = item.Status;
        if (from == to)
        {
            // A no-op is legal, but it must not overwrite a reason that was already recorded.
            if (!string.IsNullOrWhiteSpace(reason)) item.StatusReason = TextUtil.Truncate(reason, 500);
            return true;
        }
        if (!Can(from, to, actor))
        {
            error = Explain(from, to, actor);
            return false;
        }
        item.Status = to;
        item.StatusActor = actor == NewsStatusActor.Operator ? "operator" : "pipeline";
        item.StatusReason = TextUtil.Truncate(
            string.IsNullOrWhiteSpace(reason) ? $"{from} -> {to}" : reason, 500);
        return true;
    }

    /// <summary>Pipeline-side wrapper: an illegal automatic transition is a defect, not a request,
    /// so it throws and the caller's rollback decides what to do with the row.</summary>
    public static void ApplyOrThrow(NewsItem item, NewsStatus to, string? reason = null) =>
        ThrowIfFailed(item, to, NewsStatusActor.Pipeline, reason);

    public static void ThrowIfFailed(NewsItem item, NewsStatus to, NewsStatusActor actor, string? reason)
    {
        if (!Apply(item, to, actor, out var error, reason))
            throw new InvalidOperationException(error);
    }

    /// <summary>Shape for the admin API: every status with its label, whether it reaches the ready
    /// feed, and what the two actors may do next. The Razor filter and the status buttons are built
    /// from this instead of a hardcoded list, so a new status cannot be half-exposed.</summary>
    public static object ToAdmin() => All.Select(s => new
    {
        value = s.ToString(),
        label = NewsStatusLabels.Label(s),
        ready = Ready.Contains(s),
        pipelineMaySet = Allowed(s, NewsStatusActor.Pipeline).Select(x => x.ToString()).ToArray(),
        operatorMaySet = Allowed(s, NewsStatusActor.Operator).Select(x => x.ToString()).ToArray(),
    }).ToList();

    private static readonly NewsStatus[] All = Enum.GetValues<NewsStatus>();
}
