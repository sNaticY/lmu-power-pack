#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Domain;

/// <summary>Executable goal shapes understood by the settlement contract.</summary>
public enum GoalPredicateKind
{
    Finished = 0,
    ClassPositionAtMost = 1,
    /// <summary>Series-only cumulative Grand Prix points at or above a configured threshold.</summary>
    ChampionshipPointsAtLeast = 2,
    /// <summary>GT3 class grid position at or better than a configured maximum.</summary>
    ClassGridPositionAtMost = 3,
    /// <summary>The player set the GT3 class minimum for one numbered sector.</summary>
    ClassFastestSector = 4,
    /// <summary>The player set the GT3 class minimum for at least one sector.</summary>
    ClassAnyFastestSector = 5,
    /// <summary>Proven same-class race overtakes at or above a configured minimum.</summary>
    OvertakesAtLeast = 6,
    /// <summary>The complete player Incident stream contains no Incident.</summary>
    ZeroIncidents = 7,
    /// <summary>The complete player Penalty stream contains no received penalty.</summary>
    ZeroReceivedPenalties = 8,
    /// <summary>The player finished with exactly zero recorded pit stops.</summary>
    ZeroPitStops = 9,
    /// <summary>Final completed lap fuel fraction is strictly below a configured fraction.</summary>
    FinishFuelFractionBelow = 10,
    /// <summary>Final completed lap virtual-energy fraction is strictly below a configured fraction.</summary>
    FinishVirtualEnergyFractionBelow = 11,
    /// <summary>Continuous same-class following within a gap for at least a duration.</summary>
    ContinuousFollowing = 12,
    PitStopsAtLeast = 13,
    RefuellingStopsAtLeast = 14,
    TyreChangesAtLeast = 15,
    WetTyreChangesAtLeast = 16,
    DryTyreChangesAtLeast = 17,
    StartedOnWetTyres = 18
}

/// <summary>
/// Explicit scoring scope for a goal predicate. Only GT3 is supported in the first contract;
/// an overall-position scope is deliberately not representable.
/// </summary>
public enum GoalClassScope
{
    GT3 = 0
}

/// <summary>
/// Immutable, versioned executable goal predicate. Version 1 supports the original finish,
/// class-position and cumulative-points shapes plus the original star-goal types: class grid
/// position, class sector minima, proven overtakes, strict zero incident/penalty/pit-stop counts,
/// final fuel/virtual-energy fractions and continuous following.
/// Every kind owns exactly one parameter subset; unknown versions, kinds, scopes, foreign class
/// scopes or unrelated parameters fail closed. Authored goal titles are never interpreted.
/// </summary>
public sealed record GoalPredicate(
    int Version,
    GoalPredicateKind Kind,
    GoalClassScope ClassScope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ClassPosition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinimumPoints = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Sector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinimumOvertakes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MaximumRemainingFraction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MaximumGapSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MinimumDurationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinimumCount = null)
{
    public const int V1 = 1;

    public static GoalPredicate Finished() =>
        new(V1, GoalPredicateKind.Finished, GoalClassScope.GT3);

    public static GoalPredicate ClassPositionAtMost(int maximum) =>
        new(V1, GoalPredicateKind.ClassPositionAtMost, GoalClassScope.GT3, maximum);

    /// <summary>Cumulative series points threshold; only the final round can award this goal.</summary>
    public static GoalPredicate ChampionshipPointsAtLeast(int minimum) =>
        new(V1, GoalPredicateKind.ChampionshipPointsAtLeast, GoalClassScope.GT3, MinimumPoints: minimum);

    public static GoalPredicate ClassGridPositionAtMost(int maximum) =>
        new(V1, GoalPredicateKind.ClassGridPositionAtMost, GoalClassScope.GT3, maximum);

    public static GoalPredicate ClassFastestSector(int sector) =>
        new(V1, GoalPredicateKind.ClassFastestSector, GoalClassScope.GT3, Sector: sector);

    public static GoalPredicate ClassAnyFastestSector() =>
        new(V1, GoalPredicateKind.ClassAnyFastestSector, GoalClassScope.GT3);

    public static GoalPredicate OvertakesAtLeast(int minimum) =>
        new(V1, GoalPredicateKind.OvertakesAtLeast, GoalClassScope.GT3, MinimumOvertakes: minimum);

    public static GoalPredicate ZeroIncidents() =>
        new(V1, GoalPredicateKind.ZeroIncidents, GoalClassScope.GT3);

    public static GoalPredicate ZeroReceivedPenalties() =>
        new(V1, GoalPredicateKind.ZeroReceivedPenalties, GoalClassScope.GT3);

    public static GoalPredicate ZeroPitStops() =>
        new(V1, GoalPredicateKind.ZeroPitStops, GoalClassScope.GT3);

    public static GoalPredicate FinishFuelFractionBelow(double maximumRemainingFraction) =>
        new(V1, GoalPredicateKind.FinishFuelFractionBelow, GoalClassScope.GT3,
            MaximumRemainingFraction: maximumRemainingFraction);

    public static GoalPredicate FinishVirtualEnergyFractionBelow(double maximumRemainingFraction) =>
        new(V1, GoalPredicateKind.FinishVirtualEnergyFractionBelow, GoalClassScope.GT3,
            MaximumRemainingFraction: maximumRemainingFraction);

    public static GoalPredicate ContinuousFollowing(double maximumGapSeconds, double minimumDurationSeconds) =>
        new(V1, GoalPredicateKind.ContinuousFollowing, GoalClassScope.GT3,
            MaximumGapSeconds: maximumGapSeconds, MinimumDurationSeconds: minimumDurationSeconds);

    public static GoalPredicate PitStopsAtLeast(int count) => ServiceCount(GoalPredicateKind.PitStopsAtLeast, count);
    public static GoalPredicate RefuellingStopsAtLeast(int count) => ServiceCount(GoalPredicateKind.RefuellingStopsAtLeast, count);
    public static GoalPredicate TyreChangesAtLeast(int count) => ServiceCount(GoalPredicateKind.TyreChangesAtLeast, count);
    public static GoalPredicate WetTyreChangesAtLeast(int count) => ServiceCount(GoalPredicateKind.WetTyreChangesAtLeast, count);
    public static GoalPredicate DryTyreChangesAtLeast(int count) => ServiceCount(GoalPredicateKind.DryTyreChangesAtLeast, count);
    public static GoalPredicate StartedOnWetTyres() => new(V1, GoalPredicateKind.StartedOnWetTyres, GoalClassScope.GT3);
    private static GoalPredicate ServiceCount(GoalPredicateKind kind, int count) =>
        new(V1, kind, GoalClassScope.GT3, MinimumCount: count);

    [JsonIgnore]
    public bool NeedsServiceTelemetry => Kind is GoalPredicateKind.RefuellingStopsAtLeast
        or GoalPredicateKind.TyreChangesAtLeast or GoalPredicateKind.WetTyreChangesAtLeast
        or GoalPredicateKind.DryTyreChangesAtLeast or GoalPredicateKind.StartedOnWetTyres;

    /// <summary>False for every unknown version, kind, scope or kind-specific parameter set.</summary>
    [JsonIgnore]
    public bool IsSupported => MinimumCount is not null
        ? Version == V1 && ClassScope == GoalClassScope.GT3 && MinimumCount is >= 1 and <= 99
            && Kind is (GoalPredicateKind.PitStopsAtLeast or GoalPredicateKind.RefuellingStopsAtLeast
                or GoalPredicateKind.TyreChangesAtLeast or GoalPredicateKind.WetTyreChangesAtLeast
                or GoalPredicateKind.DryTyreChangesAtLeast)
            && NoParameters(this with { MinimumCount = null })
        : this switch
    {
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.StartedOnWetTyres } p
            when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.Finished } p
            when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ClassPositionAtMost }
            p when p.ClassPosition is >= 1 and <= 99 && OnlyClassPosition(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ChampionshipPointsAtLeast }
            p when p.MinimumPoints is >= 1 and <= 999 && OnlyMinimumPoints(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ClassGridPositionAtMost }
            p when p.ClassPosition is >= 1 and <= 99 && OnlyClassPosition(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ClassFastestSector }
            p when p.Sector is >= 1 and <= 3 && OnlySector(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ClassAnyFastestSector }
            p when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.OvertakesAtLeast }
            p when p.MinimumOvertakes is >= 1 && OnlyMinimumOvertakes(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ZeroIncidents }
            p when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ZeroReceivedPenalties }
            p when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ZeroPitStops }
            p when NoParameters(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.FinishFuelFractionBelow }
            p when IsFraction(p.MaximumRemainingFraction) && OnlyMaximumRemainingFraction(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.FinishVirtualEnergyFractionBelow }
            p when IsFraction(p.MaximumRemainingFraction) && OnlyMaximumRemainingFraction(p) => true,
        { Version: V1, ClassScope: GoalClassScope.GT3, Kind: GoalPredicateKind.ContinuousFollowing }
            p when IsPositive(p.MaximumGapSeconds) && IsPositive(p.MinimumDurationSeconds)
                && OnlyFollowing(p) => true,
        _ => false
    };

    private static bool IsFraction(double? value) => value is > 0 and <= 1;
    private static bool IsPositive(double? value) => value is { } number && double.IsFinite(number) && number > 0;

    private static bool NoParameters(GoalPredicate p) =>
        p.ClassPosition is null && p.MinimumPoints is null && p.Sector is null
        && p.MinimumOvertakes is null && p.MaximumRemainingFraction is null
        && p.MaximumGapSeconds is null && p.MinimumDurationSeconds is null;

    private static bool OnlyClassPosition(GoalPredicate p) =>
        p.MinimumPoints is null && p.Sector is null && p.MinimumOvertakes is null
        && p.MaximumRemainingFraction is null && p.MaximumGapSeconds is null
        && p.MinimumDurationSeconds is null;

    private static bool OnlyMinimumPoints(GoalPredicate p) =>
        p.ClassPosition is null && p.Sector is null && p.MinimumOvertakes is null
        && p.MaximumRemainingFraction is null && p.MaximumGapSeconds is null
        && p.MinimumDurationSeconds is null;

    private static bool OnlySector(GoalPredicate p) =>
        p.ClassPosition is null && p.MinimumPoints is null && p.MinimumOvertakes is null
        && p.MaximumRemainingFraction is null && p.MaximumGapSeconds is null
        && p.MinimumDurationSeconds is null;

    private static bool OnlyMinimumOvertakes(GoalPredicate p) =>
        p.ClassPosition is null && p.MinimumPoints is null && p.Sector is null
        && p.MaximumRemainingFraction is null && p.MaximumGapSeconds is null
        && p.MinimumDurationSeconds is null;

    private static bool OnlyMaximumRemainingFraction(GoalPredicate p) =>
        p.ClassPosition is null && p.MinimumPoints is null && p.Sector is null
        && p.MinimumOvertakes is null && p.MaximumGapSeconds is null
        && p.MinimumDurationSeconds is null;

    private static bool OnlyFollowing(GoalPredicate p) =>
        p.ClassPosition is null && p.MinimumPoints is null && p.Sector is null
        && p.MinimumOvertakes is null && p.MaximumRemainingFraction is null;
}

/// <summary>
/// An independent achievement target. Carries a StableGoalId and the star value awarded
/// when it is claimed. Stars are per-goal independent achievements, not mutually-exclusive ranks.
/// <see cref="Predicate"/> is optional so legacy authored content keeps its exact serialized
/// shape and digest; an absent predicate can never activate settlement for that goal.
/// </summary>
public sealed record GoalDefinition(
    StableGoalId Id,
    string Title,
    int Stars = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalPredicate? Predicate = null);

/// <summary>
/// One stage (round) of an event. A single event has exactly one stage;
/// a championship has one stage per round and expands into these in the detail view.
/// </summary>
public sealed record StageDefinition(StageId Id, string Title, IReadOnlyList<GoalDefinition> Goals)
{
    public StageRaceInfo? RaceInfo { get; init; }
}

/// <summary>Optional authored race information; not inferred from ownership requirements.</summary>
public sealed record StageRaceInfo(string Venue, string Format, int DurationMinutes);

/// <summary>
/// An event definition (content). <see cref="Prerequisites"/> is an OR group: any one
/// prerequisite with at least one claimed star satisfies the prerequisite condition.
/// RequiredGrade and StarsRequired are separate AND conditions. Ownership must be
/// satisfied across all five categories.
/// </summary>
public sealed record EventDefinition(
    EventId Id,
    string Title,
    EventType Type,
    LicenseGrade RequiredGrade,
    int StarsRequired,
    IReadOnlyList<EventId> Prerequisites,
    OwnershipRequirements Ownership,
    IReadOnlyList<StageDefinition> Stages,
    IReadOnlyList<GoalDefinition> OverallGoals)
{
    /// <summary>All goals (stage goals + overall goals).</summary>
    public IEnumerable<GoalDefinition> AllGoals =>
        Stages.SelectMany(s => s.Goals).Concat(OverallGoals);
}
