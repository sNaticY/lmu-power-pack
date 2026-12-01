using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Domain;

// No RunId here: a technical restart must retain the pre-bound SessionId.
public sealed record OfficialSessionBinding(SessionId SessionId, SessionKind Kind);

public enum OfficialEntryIntent { LoadWeekend }

public sealed record FrozenOwnership(
    ImmutableArray<string> Dlc, ImmutableArray<string> Cars, ImmutableArray<string> Tracks,
    ImmutableArray<string> Seasons, ImmutableArray<string> ContentLicenses);

public sealed record FrozenStage(
    StageId Id, string Title, StageRaceInfo? RaceInfo, ImmutableArray<GoalDefinition> Goals);

/// <summary>
/// All currently authored event fields, copied rather than retaining mutable catalog lists.
/// Goal titles are not executable predicates; an optional <see cref="GoalDefinition.Predicate"/>
/// is copied at entry capture, before any dispatch, and can never be attached retrospectively.
/// <see cref="PredicateVersion"/> is omitted for legacy content so existing serialized content and
/// its digest are unchanged; new content records the versioned predicate mapping in its digest.
/// </summary>
public sealed record FrozenOfficialEvent(
    string RulesVersion, EventId Id, string Title, EventType Type, LicenseGrade RequiredGrade,
    int StarsRequired, ImmutableArray<EventId> Prerequisites, FrozenOwnership Ownership,
    ImmutableArray<FrozenStage> Stages, ImmutableArray<GoalDefinition> OverallGoals,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PredicateVersion = null)
{
    public static FrozenOfficialEvent Capture(EventDefinition ev, string rulesVersion)
    {
        var stages = ev.Stages
            .Select(s => new FrozenStage(s.Id, s.Title, s.RaceInfo, s.Goals.ToImmutableArray()))
            .ToImmutableArray();
        var overallGoals = ev.OverallGoals.ToImmutableArray();
        return new FrozenOfficialEvent(
            rulesVersion, ev.Id, ev.Title, ev.Type, ev.RequiredGrade, ev.StarsRequired,
            ev.Prerequisites.ToImmutableArray(),
            new FrozenOwnership(Sort(ev.Ownership.Dlc), Sort(ev.Ownership.Cars), Sort(ev.Ownership.Tracks),
                Sort(ev.Ownership.Seasons), Sort(ev.Ownership.ContentLicenses)),
            stages, overallGoals, FrozenPredicateVersion(stages, overallGoals));
    }

    private static ImmutableArray<string> Sort(IEnumerable<string> values) =>
        values.OrderBy(v => v, StringComparer.Ordinal).ToImmutableArray();

    /// <summary>
    /// Null only when no frozen goal has a predicate (legacy content). The first frozen predicate's
    /// version is retained as-is; unsupported or mixed versions are rejected later rather than
    /// silently rewritten to the current version or treated as legacy.
    /// </summary>
    private static int? FrozenPredicateVersion(
        ImmutableArray<FrozenStage> stages, ImmutableArray<GoalDefinition> overallGoals)
    {
        foreach (var goal in stages.SelectMany(stage => stage.Goals).Concat(overallGoals))
            if (goal.Predicate is { } predicate)
                return predicate.Version;
        return null;
    }
}

public sealed record OfficialAttemptBinding(
    CareerId CareerId, EventId EventId, AttemptId AttemptId, StageId StageId,
    OfficialEntryIntent Intent, DateTime BoundAtUtc, FrozenOfficialEvent Content, string ContentSha256,
    ImmutableArray<OfficialSessionBinding> Sessions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExecutionProfileSha256 = null);

public abstract record OfficialEntryResult
{
    private OfficialEntryResult() { }
    public sealed record Bound(OfficialAttemptBinding Binding) : OfficialEntryResult;
    public sealed record Locked(IReadOnlyList<LockReason> Reasons) : OfficialEntryResult;
    public sealed record Busy(CareerId OwnerCareerId, AttemptId AttemptId) : OfficialEntryResult;
    public sealed record Invalid(string Reason) : OfficialEntryResult;
}
