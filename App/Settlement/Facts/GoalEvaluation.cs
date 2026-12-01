using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Settlement.Facts;

/// <summary>Verified-data-only evaluation status. Unknown is never collapsed into NotMet.</summary>
internal enum GoalEvaluationStatus
{
    Met,
    NotMet,
    Unknown
}

/// <summary>Stable explanation for one evaluation; titles are never interpreted.</summary>
internal enum GoalEvaluationReason
{
    RaceFinishedNormally,
    ClassPositionAtMostMet,
    ClassPositionAboveMaximum,
    QualifyingDoesNotAwardStars,
    RaceDidNotFinish,
    FactsNotReady,
    MissingPredicate,
    UnsupportedPredicateVersion,
    UnsupportedPredicateKind,
    UnsupportedClassScope,
    InvalidClassPositionParameter,
    UnknownSessionKind,
    MissingFinishStatus,
    UnrecognizedFinishStatus,
    MissingClassPosition,
    ChampionshipPointsMet,
    ChampionshipPointsBelowMinimum,
    MissingChampionshipPoints,
    InvalidGoalParameters,
    MissingClassGridPosition,
    ClassGridPositionAtMostMet,
    ClassGridPositionAboveMaximum,
    MissingSectorFacts,
    ClassFastestSectorMet,
    SectorNotClassFastest,
    ClassAnyFastestSectorMet,
    NoClassFastestSector,
    MissingTelemetryProof,
    MissingFollowingProof,
    OvertakesAtLeastMet,
    OvertakesBelowMinimum,
    OvertakesNotDecisive,
    MissingIncidentCount,
    ZeroIncidentsMet,
    IncidentsRecorded,
    MissingPenaltyCount,
    ZeroReceivedPenaltiesMet,
    ReceivedPenaltiesRecorded,
    MissingPitStopCount,
    ZeroPitStopsMet,
    PitStopsRecorded,
    MissingFinishFuelFraction,
    FinishFuelFractionBelowMaximum,
    FinishFuelFractionAtOrAboveMaximum,
    MissingFinishVirtualEnergyFraction,
    FinishVirtualEnergyBelowMaximum,
    FinishVirtualEnergyAtOrAboveMaximum,
    ContinuousFollowingMet,
    ContinuousFollowingNotDecisive,
    PitStopsAtLeastMet,
    PitStopsBelowMinimum,
    ServiceActionProven,
    ServiceActionNotProven,
    MissingServiceProof,
    StartedOnWetTyresMet,
    DidNotStartOnWetTyres
}

/// <summary>Exact verified evidence reference retained on each evaluation.</summary>
internal sealed record GoalEvidenceReference(string Sha256, long Length)
{
    public override string ToString() => $"{Sha256}:{Length}";
}

/// <summary>
/// Pure inputs to goal evaluation. <see cref="AreFactsReady"/> is mandatory so a caller cannot
/// silently default unverified inputs to ready; when false no goal can become Met or NotMet.
/// Overall position is deliberately absent: a missing class position can never fall back to an
/// overall position.
/// </summary>
internal sealed record GoalEvaluationFacts(
    SessionKind? SessionKind,
    string? FinishStatus,
    int? ClassPosition,
    bool AreFactsReady,
    ImmutableArray<GoalEvidenceReference> Evidence = default,
    int? ChampionshipPoints = null,
    OfficialVerifiedGoalFacts? GoalFacts = null);

/// <summary>Per-goal outcome; carries the frozen predicate, reason and evidence references.</summary>
internal sealed record GoalEvaluation(
    StableGoalId GoalId,
    GoalPredicate? Predicate,
    GoalEvaluationStatus Status,
    GoalEvaluationReason Reason,
    int? ClassPosition,
    ImmutableArray<GoalEvidenceReference> Evidence);

internal sealed record GoalEvaluationResult(ImmutableArray<GoalEvaluation> Goals)
{
    /// <summary>True when any goal fact is unknown. Use <see cref="HasBlockingUnknown"/> to decide
    /// whether settlement must stop; an optional measurement may remain Unknown without a star.</summary>
    public bool HasUnknown =>
        !Goals.IsDefaultOrEmpty && Goals.Any(goal => goal.Status == GoalEvaluationStatus.Unknown);

    /// <summary>
    /// True only when an unknown blocks the whole settlement. A missing optional measurement keeps
    /// its own goal Unknown and grants no star, but independent safety and other known goals settle.
    /// Unsupported configuration, invalid parameters, base XML/facts readiness and finish-state
    /// problems remain blocking.
    /// </summary>
    public bool HasBlockingUnknown =>
        !Goals.IsDefaultOrEmpty && Goals.Any(goal => goal.Status == GoalEvaluationStatus.Unknown
            && !GoalEvaluator.IsMeasurementOnlyUnknown(goal));

    public ImmutableArray<StableGoalId> MetGoalIds =>
        Goals.IsDefaultOrEmpty
            ? ImmutableArray<StableGoalId>.Empty
            : Goals.Where(goal => goal.Status == GoalEvaluationStatus.Met)
                .Select(goal => goal.GoalId)
                .ToImmutableArray();
}

/// <summary>
/// Pure, replayable goal evaluator. It only reads observed facts; it never awards stars, writes a
/// ledger/receipt, or mutates a career. Qualifying and DNF sessions can never produce Met.
/// </summary>
internal static class GoalEvaluator
{
    private const string FinishedNormally = "Finished Normally";
    private const string Dnf = "DNF";

    internal static GoalEvaluationResult Evaluate(
        IEnumerable<GoalDefinition> goals, GoalEvaluationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(facts);

        var evidence = facts.Evidence.IsDefault
            ? ImmutableArray<GoalEvidenceReference>.Empty
            : facts.Evidence;
        var results = goals
            .Select(goal => EvaluateGoal(goal, facts, evidence))
            .OrderBy(goal => goal.GoalId.Value, StringComparer.Ordinal)
            .ToImmutableArray();
        return new GoalEvaluationResult(results);
    }

    private static GoalEvaluation EvaluateGoal(
        GoalDefinition goal, GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (!facts.AreFactsReady)
            return Unknown(goal, facts, GoalEvaluationReason.FactsNotReady, evidence);

        var predicate = goal.Predicate;
        if (predicate is null)
            return Unknown(goal, facts, GoalEvaluationReason.MissingPredicate, evidence);
        if (predicate.Version != GoalPredicate.V1)
            return Unknown(goal, facts, GoalEvaluationReason.UnsupportedPredicateVersion, evidence);
        if (predicate.ClassScope != GoalClassScope.GT3)
            return Unknown(goal, facts, GoalEvaluationReason.UnsupportedClassScope, evidence);
        if (!Enum.IsDefined(predicate.Kind))
            return Unknown(goal, facts, GoalEvaluationReason.UnsupportedPredicateKind, evidence);
        if (!predicate.IsSupported)
            return Unknown(goal, facts, InvalidParameterReason(predicate), evidence);

        return facts.SessionKind switch
        {
            SessionKind.Qualifying => NotMet(goal, facts, GoalEvaluationReason.QualifyingDoesNotAwardStars, evidence),
            SessionKind.Race => EvaluateRace(goal, predicate, facts, evidence),
            _ => Unknown(goal, facts, GoalEvaluationReason.UnknownSessionKind, evidence)
        };
    }

    private static GoalEvaluation EvaluateRace(
        GoalDefinition goal, GoalPredicate predicate, GoalEvaluationFacts facts,
        ImmutableArray<GoalEvidenceReference> evidence)
    {
        // Cumulative series points are independent of this round's finish status: a DNF still scores
        // zero and the accumulated total may already satisfy the threshold.
        if (predicate.Kind == GoalPredicateKind.ChampionshipPointsAtLeast)
        {
            if (facts.ChampionshipPoints is not { } points)
                return Unknown(goal, facts, GoalEvaluationReason.MissingChampionshipPoints, evidence);
            return points >= predicate.MinimumPoints!.Value
                ? Met(goal, facts, GoalEvaluationReason.ChampionshipPointsMet, evidence)
                : NotMet(goal, facts, GoalEvaluationReason.ChampionshipPointsBelowMinimum, evidence);
        }

        var status = facts.FinishStatus;
        if (string.IsNullOrWhiteSpace(status))
            return Unknown(goal, facts, GoalEvaluationReason.MissingFinishStatus, evidence);
        if (string.Equals(status, Dnf, StringComparison.OrdinalIgnoreCase))
            return NotMet(goal, facts, GoalEvaluationReason.RaceDidNotFinish, evidence);
        if (!string.Equals(status, FinishedNormally, StringComparison.OrdinalIgnoreCase))
            return Unknown(goal, facts, GoalEvaluationReason.UnrecognizedFinishStatus, evidence);

        return predicate.Kind switch
        {
            GoalPredicateKind.Finished => Met(goal, facts, GoalEvaluationReason.RaceFinishedNormally, evidence),
            GoalPredicateKind.ClassPositionAtMost => EvaluateClassPosition(goal, predicate, facts, evidence),
            GoalPredicateKind.ClassGridPositionAtMost => EvaluateClassGridPosition(goal, predicate, facts, evidence),
            GoalPredicateKind.ClassFastestSector => EvaluateClassFastestSector(goal, predicate, facts, evidence),
            GoalPredicateKind.ClassAnyFastestSector => EvaluateClassAnyFastestSector(goal, facts, evidence),
            GoalPredicateKind.OvertakesAtLeast => EvaluateOvertakes(goal, predicate, facts, evidence),
            GoalPredicateKind.ZeroIncidents => EvaluateZeroCount(goal, facts, facts.GoalFacts?.IncidentCount,
                GoalEvaluationReason.MissingIncidentCount, GoalEvaluationReason.ZeroIncidentsMet,
                GoalEvaluationReason.IncidentsRecorded, evidence),
            GoalPredicateKind.ZeroReceivedPenalties => EvaluateZeroCount(goal, facts,
                facts.GoalFacts?.ReceivedPenaltyCount, GoalEvaluationReason.MissingPenaltyCount,
                GoalEvaluationReason.ZeroReceivedPenaltiesMet,
                GoalEvaluationReason.ReceivedPenaltiesRecorded, evidence),
            GoalPredicateKind.ZeroPitStops => EvaluateZeroCount(goal, facts, facts.GoalFacts?.PitStops,
                GoalEvaluationReason.MissingPitStopCount, GoalEvaluationReason.ZeroPitStopsMet,
                GoalEvaluationReason.PitStopsRecorded, evidence),
            GoalPredicateKind.FinishFuelFractionBelow => EvaluateFraction(goal, predicate, facts, evidence,
                facts.GoalFacts?.FinishFuelFraction, GoalEvaluationReason.MissingFinishFuelFraction,
                GoalEvaluationReason.FinishFuelFractionBelowMaximum,
                GoalEvaluationReason.FinishFuelFractionAtOrAboveMaximum),
            GoalPredicateKind.FinishVirtualEnergyFractionBelow => EvaluateFraction(goal, predicate, facts,
                evidence, facts.GoalFacts?.FinishVirtualEnergyFraction,
                GoalEvaluationReason.MissingFinishVirtualEnergyFraction,
                GoalEvaluationReason.FinishVirtualEnergyBelowMaximum,
                GoalEvaluationReason.FinishVirtualEnergyAtOrAboveMaximum),
            GoalPredicateKind.ContinuousFollowing => EvaluateContinuousFollowing(goal, predicate, facts, evidence),
            GoalPredicateKind.PitStopsAtLeast => facts.GoalFacts?.PitStops is { } stops
                ? stops >= predicate.MinimumCount!.Value
                    ? Met(goal, facts, GoalEvaluationReason.PitStopsAtLeastMet, evidence)
                    : NotMet(goal, facts, GoalEvaluationReason.PitStopsBelowMinimum, evidence)
                : Unknown(goal, facts, GoalEvaluationReason.MissingPitStopCount, evidence),
            _ when predicate.NeedsServiceTelemetry => EvaluateService(goal, predicate, facts, evidence),
            _ => Unknown(goal, facts, GoalEvaluationReason.UnsupportedPredicateKind, evidence)
        };
    }

    private static GoalEvaluation EvaluateService(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (predicate.Kind == GoalPredicateKind.RefuellingStopsAtLeast
            && facts.GoalFacts?.ProvenRefuellingStops is { } xmlStops && xmlStops >= predicate.MinimumCount!.Value)
            return Met(goal, facts, GoalEvaluationReason.ServiceActionProven, evidence);
        if (!UsableTelemetry(facts.GoalFacts?.Telemetry, out var proof) || proof.Services is not { IsValid: true } service)
            return Unknown(goal, facts, GoalEvaluationReason.MissingServiceProof, evidence);
        if (predicate.Kind == GoalPredicateKind.StartedOnWetTyres)
            return service.StartedOnWetTyres is { } wet
                ? wet ? Met(goal, facts, GoalEvaluationReason.StartedOnWetTyresMet, evidence)
                    : NotMet(goal, facts, GoalEvaluationReason.DidNotStartOnWetTyres, evidence)
                : Unknown(goal, facts, GoalEvaluationReason.MissingServiceProof, evidence);
        var count = predicate.Kind switch
        {
            GoalPredicateKind.RefuellingStopsAtLeast => service.RefuellingStops,
            GoalPredicateKind.TyreChangesAtLeast => service.TyreChanges,
            GoalPredicateKind.WetTyreChangesAtLeast => service.WetTyreChanges,
            GoalPredicateKind.DryTyreChangesAtLeast => service.DryTyreChanges,
            _ => -1
        };
        return count >= predicate.MinimumCount!.Value
            ? Met(goal, facts, GoalEvaluationReason.ServiceActionProven, evidence)
            : Unknown(goal, facts, GoalEvaluationReason.ServiceActionNotProven, evidence);
    }

    private static GoalEvaluation EvaluateClassPosition(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (facts.ClassPosition is not { } position || position <= 0)
            return Unknown(goal, facts, GoalEvaluationReason.MissingClassPosition, evidence);
        return position <= predicate.ClassPosition!.Value
            ? Met(goal, facts, GoalEvaluationReason.ClassPositionAtMostMet, evidence)
            : NotMet(goal, facts, GoalEvaluationReason.ClassPositionAboveMaximum, evidence);
    }

    private static GoalEvaluation EvaluateClassGridPosition(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (facts.GoalFacts?.ClassGridPosition is not { } position || position <= 0)
            return Unknown(goal, facts, GoalEvaluationReason.MissingClassGridPosition, evidence);
        return position <= predicate.ClassPosition!.Value
            ? Met(goal, facts, GoalEvaluationReason.ClassGridPositionAtMostMet, evidence)
            : NotMet(goal, facts, GoalEvaluationReason.ClassGridPositionAboveMaximum, evidence);
    }

    private static GoalEvaluation EvaluateClassFastestSector(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence) =>
        SectorStatus(facts.GoalFacts, predicate.Sector!.Value) switch
        {
            GoalEvaluationStatus.Met => Met(goal, facts, GoalEvaluationReason.ClassFastestSectorMet, evidence),
            GoalEvaluationStatus.NotMet => NotMet(goal, facts, GoalEvaluationReason.SectorNotClassFastest, evidence),
            _ => Unknown(goal, facts, GoalEvaluationReason.MissingSectorFacts, evidence)
        };

    private static GoalEvaluation EvaluateClassAnyFastestSector(GoalDefinition goal,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        var statuses = Enumerable.Range(1, 3).Select(sector => SectorStatus(facts.GoalFacts, sector)).ToArray();
        if (statuses.Any(status => status == GoalEvaluationStatus.Met))
            return Met(goal, facts, GoalEvaluationReason.ClassAnyFastestSectorMet, evidence);
        if (statuses.All(status => status == GoalEvaluationStatus.NotMet))
            return NotMet(goal, facts, GoalEvaluationReason.NoClassFastestSector, evidence);
        return Unknown(goal, facts, GoalEvaluationReason.MissingSectorFacts, evidence);
    }

    /// <summary>Met/NotMet only when the sector fact is complete; otherwise null (Unknown).</summary>
    private static GoalEvaluationStatus? SectorStatus(OfficialVerifiedGoalFacts? facts, int sector)
    {
        if (facts is null || facts.Sectors.IsDefaultOrEmpty)
            return null;
        var observed = facts.Sectors.FirstOrDefault(candidate => candidate?.Sector == sector);
        if (observed is not { Complete: true } || observed.PlayerBestSeconds is not { } player
            || observed.ClassBestSeconds is not { } best)
            return null;
        // Equal sector times tie: the published class minimum includes the player's own best.
        return player <= best ? GoalEvaluationStatus.Met : GoalEvaluationStatus.NotMet;
    }

    private static GoalEvaluation EvaluateOvertakes(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (!UsableTelemetry(facts.GoalFacts?.Telemetry, out var proof))
            return Unknown(goal, facts, GoalEvaluationReason.MissingTelemetryProof, evidence);
        if (proof.ProvenOvertakes >= predicate.MinimumOvertakes!.Value)
            return Met(goal, facts, GoalEvaluationReason.OvertakesAtLeastMet, evidence);
        return proof.OvertakesDecisive
            ? NotMet(goal, facts, GoalEvaluationReason.OvertakesBelowMinimum, evidence)
            : Unknown(goal, facts, GoalEvaluationReason.OvertakesNotDecisive, evidence);
    }

    private static bool UsableTelemetry(TelemetryGoalProof? proof, out TelemetryGoalProof usable)
    {
        if (proof is { Complete: true } && OfficialVerifiedGoalFacts.TelemetryIsStructurallyValid(proof))
        {
            usable = proof;
            return true;
        }
        usable = null!;
        return false;
    }

    private static GoalEvaluation EvaluateZeroCount(GoalDefinition goal, GoalEvaluationFacts facts,
        int? count, GoalEvaluationReason missing, GoalEvaluationReason met, GoalEvaluationReason notMet,
        ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (count is not { } value)
            return Unknown(goal, facts, missing, evidence);
        return value == 0 ? Met(goal, facts, met, evidence) : NotMet(goal, facts, notMet, evidence);
    }

    private static GoalEvaluation EvaluateFraction(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence, double? observed,
        GoalEvaluationReason missing, GoalEvaluationReason met, GoalEvaluationReason notMet)
    {
        if (observed is not { } value)
            return Unknown(goal, facts, missing, evidence);
        return value < predicate.MaximumRemainingFraction!.Value
            ? Met(goal, facts, met, evidence) : NotMet(goal, facts, notMet, evidence);
    }

    private static GoalEvaluation EvaluateContinuousFollowing(GoalDefinition goal, GoalPredicate predicate,
        GoalEvaluationFacts facts, ImmutableArray<GoalEvidenceReference> evidence)
    {
        if (!UsableTelemetry(facts.GoalFacts?.Telemetry, out var proof))
            return Unknown(goal, facts, GoalEvaluationReason.MissingTelemetryProof, evidence);
        // A following entry is bound to both the authored goal id and the measured gap; a lower
        // duration threshold reuses the same proven lower bound, a longer one simply fails it.
        var following = proof.Following.FirstOrDefault(item =>
            string.Equals(item.GoalId, goal.Id.Value, StringComparison.Ordinal)
            && item.MaximumGapSeconds == predicate.MaximumGapSeconds!.Value);
        if (following is null)
            return Unknown(goal, facts, GoalEvaluationReason.MissingFollowingProof, evidence);
        if (following.ProvenDurationSeconds >= predicate.MinimumDurationSeconds!.Value)
            return Met(goal, facts, GoalEvaluationReason.ContinuousFollowingMet, evidence);
        // Telemetry proves a lower bound. An under-sampled/unproven window is Unknown, never a
        // fabricated continuous-following failure; the proof's Decisive flag only marks success.
        return Unknown(goal, facts, GoalEvaluationReason.ContinuousFollowingNotDecisive, evidence);
    }

    private static GoalEvaluationReason InvalidParameterReason(GoalPredicate predicate) =>
        predicate.Kind is GoalPredicateKind.Finished or GoalPredicateKind.ClassPositionAtMost
            or GoalPredicateKind.ChampionshipPointsAtLeast
            ? GoalEvaluationReason.InvalidClassPositionParameter
            : GoalEvaluationReason.InvalidGoalParameters;

    /// <summary>Goal kinds whose missing per-goal evidence is an optional measurement, not a base
    /// fact. Their Unknown status may be persisted in a v2 receipt without a star.</summary>
    internal static bool IsOptionalMeasurementKind(GoalPredicateKind kind) =>
        kind is GoalPredicateKind.ClassGridPositionAtMost or GoalPredicateKind.ClassFastestSector
            or GoalPredicateKind.ClassAnyFastestSector or GoalPredicateKind.OvertakesAtLeast
            or GoalPredicateKind.ZeroIncidents or GoalPredicateKind.ZeroReceivedPenalties
            or GoalPredicateKind.ZeroPitStops or GoalPredicateKind.FinishFuelFractionBelow
             or GoalPredicateKind.FinishVirtualEnergyFractionBelow or GoalPredicateKind.ContinuousFollowing
             or GoalPredicateKind.PitStopsAtLeast or GoalPredicateKind.RefuellingStopsAtLeast
             or GoalPredicateKind.TyreChangesAtLeast or GoalPredicateKind.WetTyreChangesAtLeast
             or GoalPredicateKind.DryTyreChangesAtLeast or GoalPredicateKind.StartedOnWetTyres;

    /// <summary>
    /// A missing optional measurement fact can never block independent safety settlement. Only the
    /// explicit per-goal measurement-unavailable reasons are optional; unsupported configuration,
    /// invalid parameters, base XML readiness and finish-state unknowns still block.
    /// </summary>
    internal static bool IsMeasurementOnlyUnknown(GoalEvaluation evaluation) =>
        evaluation.Status == GoalEvaluationStatus.Unknown && evaluation.Reason is
            GoalEvaluationReason.MissingClassGridPosition
            or GoalEvaluationReason.MissingSectorFacts
            or GoalEvaluationReason.MissingTelemetryProof
            or GoalEvaluationReason.MissingFollowingProof
            or GoalEvaluationReason.OvertakesNotDecisive
            or GoalEvaluationReason.MissingIncidentCount
            or GoalEvaluationReason.MissingPenaltyCount
            or GoalEvaluationReason.MissingPitStopCount
            or GoalEvaluationReason.MissingFinishFuelFraction
            or GoalEvaluationReason.MissingFinishVirtualEnergyFraction
             or GoalEvaluationReason.ContinuousFollowingNotDecisive
             or GoalEvaluationReason.MissingServiceProof or GoalEvaluationReason.ServiceActionNotProven;

    private static GoalEvaluation Met(
        GoalDefinition goal, GoalEvaluationFacts facts, GoalEvaluationReason reason,
        ImmutableArray<GoalEvidenceReference> evidence) =>
        new(goal.Id, goal.Predicate, GoalEvaluationStatus.Met, reason, facts.ClassPosition, evidence);

    private static GoalEvaluation NotMet(
        GoalDefinition goal, GoalEvaluationFacts facts, GoalEvaluationReason reason,
        ImmutableArray<GoalEvidenceReference> evidence) =>
        new(goal.Id, goal.Predicate, GoalEvaluationStatus.NotMet, reason, facts.ClassPosition, evidence);

    private static GoalEvaluation Unknown(
        GoalDefinition goal, GoalEvaluationFacts facts, GoalEvaluationReason reason,
        ImmutableArray<GoalEvidenceReference> evidence) =>
        new(goal.Id, goal.Predicate, GoalEvaluationStatus.Unknown, reason, facts.ClassPosition, evidence);
}
