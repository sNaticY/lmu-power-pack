#nullable enable

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LMUPowerPack.Domain;

/// <summary>
/// An in-progress attempt. NextStageIndex points at the stage to run next; when it reaches
/// Stages.Count the edition is complete and the attempt is cleared.
/// </summary>
public sealed record ActiveAttempt(
    AttemptId Id,
    EventId EventId,
    int NextStageIndex);

/// <summary>
/// Stage-level facts for the current attempt: participation and result.
/// Settled when result is Finished or Dnf (locked, non-replayable).
/// </summary>
public sealed record StageRecord(ParticipationState Participation, ResultState Result)
{
    public bool IsSettled => Result is ResultState.Finished or ResultState.Dnf;
}

/// <summary>
/// Immutable career snapshot: the sole local fact source for map projection and pure transitions.
/// Participation and result are explicit, orthogonal facts and are never inferred from eligibility.
/// Claimed goals are keyed by (CareerId, StableGoalId) — a goal is claimed at most once per career
/// across retries and editions. No LMU state is stored here.
/// Stage records reflect the current attempt; a new attempt resets its event's stage records.
/// </summary>
public sealed record CareerState
{
    public required CareerId Id { get; init; }
    public required LicenseGrade Grade { get; init; }

    /// <summary>
    /// Whether the career's <see cref="Owned"/> set has been confirmed against the player's real
    /// content. Confirmed careers report the five distinct ownership lock reasons (DLC/car/track/
    /// season/content-license). Draft careers (offline, ownership unknown) report a single
    /// <see cref="LockReason.Unconfirmed"/> reason instead of guessing which categories are missing.
    /// </summary>
    public bool OwnershipConfirmed { get; init; } = true;

    public ImmutableHashSet<StableGoalId> ClaimedGoals { get; init; } = ImmutableHashSet<StableGoalId>.Empty;
    public Ownership Owned { get; init; } = Ownership.Empty;

    public ImmutableDictionary<EventId, ParticipationState> Participation { get; init; } =
        ImmutableDictionary<EventId, ParticipationState>.Empty;
    public ImmutableDictionary<EventId, ResultState> Results { get; init; } =
        ImmutableDictionary<EventId, ResultState>.Empty;
    public ImmutableDictionary<StageId, StageRecord> Stages { get; init; } =
        ImmutableDictionary<StageId, StageRecord>.Empty;

    public ActiveAttempt? ActiveAttempt { get; init; }

    /// <summary>Composite dedupe keys for all claims in this career.</summary>
    public IEnumerable<ClaimedGoalKey> ClaimedKeys => ClaimedGoals.Select(g => new ClaimedGoalKey(Id, g));

    public static CareerState Create(CareerId id, LicenseGrade grade, Ownership? owned = null) =>
        new() { Id = id, Grade = grade, Owned = owned ?? Ownership.Empty };

    /// <summary>
    /// Offline draft career: ownership has not been confirmed against the player's real content.
    /// <see cref="OwnershipConfirmed"/> defaults to false, so entry eligibility reports a single
    /// "unconfirmed" lock reason rather than inventing specific DLC/car/track/season/license gaps.
    /// </summary>
    public static CareerState CreateDraft(CareerId id, LicenseGrade grade, Ownership? owned = null) =>
        new() { Id = id, Grade = grade, Owned = owned ?? Ownership.Empty, OwnershipConfirmed = false };
}
