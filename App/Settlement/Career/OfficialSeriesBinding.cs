using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

/// <summary>
/// Pure series binding transitions shared by the coordinator and the settlement checks. A series
/// reuses one <see cref="ActiveAttempt"/>; each round gets its own StageId, frozen content, SessionIds,
/// execution and dispatch identity. Rounds are rebuilt from the persisted <see cref="OfficialSeriesPlan"/>,
/// never from the current mutable catalog.
/// </summary>
internal static class OfficialSeriesBinding
{
    /// <summary>Freeze every authored round, its execution profile and its optional machine mapping.</summary>
    internal static OfficialSeriesPlan CreatePlan(EventContent authored,
        IReadOnlyList<DispatchProfile?>? dispatches = null)
    {
        var stages = authored.Definition.Stages;
        if (stages.Count < 2)
            throw new InvalidOperationException("A series plan requires at least two authored rounds.");
        var rounds = stages.Select((stage, index) => new OfficialSeriesRoundPlan(
            index,
            stage.Id,
            stage.Title,
            stage.RaceInfo?.Venue ?? authored.Execution.TrackAssetId,
            authored.ExecutionFor(stage.Id),
            dispatches is not null
                ? (index < dispatches.Count ? dispatches[index] : null)
                : authored.DispatchFor(stage.Id)));
        return OfficialSeriesPlan.Create(authored.Definition.Id, authored.ContentVersion,
            authored.RulesVersion, authored.Frozen, rounds);
    }

    /// <summary>
    /// Round-exact frozen event derived from the plan. Only the chosen native vehicle varies per
    /// round; every authored stage, goal and rule version stays frozen.
    /// </summary>
    internal static FrozenOfficialEvent FrozenFor(OfficialSeriesPlan plan, int index, string carAssetId)
    {
        var content = plan.Content;
        var round = plan.RoundAt(index)
            ?? throw new InvalidOperationException("The series plan has no such round.");
        var definition = new EventDefinition(
            content.Id, content.Title, content.Type, content.RequiredGrade, content.StarsRequired,
            content.Prerequisites.ToArray(),
            // Round-scoped ownership: the binding records exactly this round's track/season and the
            // series car, so admission evidence remains unambiguous after the plan is cleared.
            OwnershipRequirements.Of(content.Ownership.Dlc, [carAssetId],
                [round.Execution.TrackAssetId], [round.Execution.Season],
                content.Ownership.ContentLicenses),
            content.Stages.Select(stage => new StageDefinition(stage.Id, stage.Title, stage.Goals)
            {
                RaceInfo = stage.RaceInfo
            }).ToArray(),
            content.OverallGoals.ToArray());
        return FrozenOfficialEvent.Capture(definition, plan.RulesVersion);
    }

    /// <summary>
    /// Bind the current NextStageIndex round to fresh SessionIds and persist its frozen car,
    /// execution, dispatch and content digest. The attempt is not re-entered.
    /// </summary>
    internal static (OfficialCareerSnapshot Next, OfficialAttemptBinding Binding) BindRound(
        OfficialCareerSnapshot current, int index, string carAssetId,
        IReadOnlyList<SessionKind> kinds, DateTime now, EventContent? authored = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentException.ThrowIfNullOrWhiteSpace(carAssetId);
        var attempt = current.Career.ActiveAttempt
            ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                "A series round requires the active attempt; do not enter a new one.");
        var plan = current.SeriesPlan
            ?? (authored is not null ? CreatePlan(authored)
                : throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                    "The series has no frozen plan."));
        if (plan.EventId != attempt.EventId || attempt.NextStageIndex != index
            || index < 0 || index >= plan.Rounds.Length)
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "The requested round is not the series' current stage.");
        var round = plan.Rounds[index];
        var lockedCar = plan.Rounds[0].SelectedCarAssetId;
        if (lockedCar is not null && !string.Equals(lockedCar, carAssetId, StringComparison.Ordinal))
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "A formal series attempt keeps its first frozen vehicle; start a new attempt to change car.");
        if (current.ActiveBinding is not null || current.ActiveExecution is not null)
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "The current round is already bound.");
        if (current.Career.Stages.TryGetValue(round.StageId, out var existing) && existing.IsSettled)
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "The current round is already settled.");

        var frozen = FrozenFor(plan, index, carAssetId);
        var execution = round.Execution with { CarAssetId = carAssetId };
        var sessions = kinds.Select(kind => new OfficialSessionBinding(
            new SessionId(Guid.NewGuid().ToString("N")), kind)).ToImmutableArray();
        var binding = new OfficialAttemptBinding(current.Career.Id, attempt.EventId, attempt.Id, round.StageId,
            OfficialEntryIntent.LoadWeekend, now, frozen,
            OfficialCareerStore.ContentFingerprint(frozen), sessions,
            OfficialCareerStore.PayloadFingerprint(execution));
        var updatedPlan = plan.BindRound(index, round with
        {
            Execution = execution,
            SelectedCarAssetId = carAssetId,
            BoundAtUtc = now,
            ContentSha256 = binding.ContentSha256
        });
        var career = current.Career with
        {
            Participation = current.Career.Participation.SetItem(attempt.EventId, ParticipationState.Entered),
            Stages = current.Career.Stages.SetItem(round.StageId,
                new StageRecord(ParticipationState.Entered, ResultState.None))
        };
        var next = current with
        {
            Career = career,
            ActiveBinding = binding,
            SeriesPlan = updatedPlan,
            Revision = checked(current.Revision + 1)
        };
        return (next, binding);
    }

    /// <summary>Round content derived only from the persisted plan and the chosen vehicle.</summary>
    internal static EventContent FrozenContent(OfficialSeriesPlan plan, int index, string carAssetId)
    {
        var round = plan.RoundAt(index)
            ?? throw new InvalidOperationException("The series plan has no such round.");
        var frozen = FrozenFor(plan, index, carAssetId);
        var execution = round.Execution with { CarAssetId = carAssetId };
        return FrozenContent(frozen, round.StageId, execution, round.Dispatch);
    }

    private static EventContent FrozenContent(FrozenOfficialEvent frozen, StageId stageId,
        ExecutionProfile execution, DispatchProfile? dispatch)
    {
        var definition = new EventDefinition(
            frozen.Id, frozen.Title, frozen.Type, frozen.RequiredGrade,
            frozen.StarsRequired, frozen.Prerequisites.ToArray(),
            OwnershipRequirements.Of(frozen.Ownership.Dlc, frozen.Ownership.Cars,
                frozen.Ownership.Tracks, frozen.Ownership.Seasons, frozen.Ownership.ContentLicenses),
            frozen.Stages.Select(stage => new StageDefinition(stage.Id, stage.Title, stage.Goals)
            {
                RaceInfo = stage.RaceInfo
            }).ToArray(),
            frozen.OverallGoals.ToArray());
        return new EventContent(frozen.RulesVersion, frozen.RulesVersion,
            definition, frozen, execution,
            new ContentProvenance("Frozen formal binding", [], [], []),
            new ContentCatalog([definition]))
        {
            StageExecutions = dispatch is null
                ? []
                : [new StageExecution(stageId, execution, dispatch)]
        };
    }
}
