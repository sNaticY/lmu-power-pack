using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Persistence;

/// <summary>
/// One round of a frozen series plan. Execution and Dispatch are copied from authored content at
/// series entry, so a restart never re-reads a mutable catalog to rebuild a bound round. The
/// selected native vehicle is recorded when that round is bound; unbound rounds keep the authored
/// default profile until the player chooses a car.
/// </summary>
public sealed record OfficialSeriesRoundPlan(
    int Index,
    StageId StageId,
    string Title,
    string Venue,
    ExecutionProfile Execution,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DispatchProfile? Dispatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SelectedCarAssetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTime? BoundAtUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ContentSha256 = null);

/// <summary>
/// Complete frozen series plan for one active attempt. Exactly one AttemptId is reused for every
/// round; each round has its own stage, binding content, execution and dispatch identity.
/// </summary>
public sealed record OfficialSeriesPlan(
    string Version,
    EventId EventId,
    string ContentVersion,
    string RulesVersion,
    /// <summary>Whole authored event frozen at entry, including every stage and goal.</summary>
    FrozenOfficialEvent Content,
    ImmutableArray<OfficialSeriesRoundPlan> Rounds,
    string Fingerprint)
{
    public const string CurrentVersion = "official-series-plan-v1";

    public static OfficialSeriesPlan Create(EventId eventId, string contentVersion, string rulesVersion,
        FrozenOfficialEvent content, IEnumerable<OfficialSeriesRoundPlan> rounds)
    {
        var plan = new OfficialSeriesPlan(CurrentVersion, eventId, contentVersion, rulesVersion,
            content, rounds.ToImmutableArray(), string.Empty);
        return plan with { Fingerprint = OfficialSeriesFingerprints.Plan(plan) };
    }

    /// <summary>Freeze one bound round without changing any other round's plan.</summary>
    public OfficialSeriesPlan BindRound(int index, OfficialSeriesRoundPlan round)
    {
        if (index < 0 || index >= Rounds.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (round.Index != index || round.StageId != Rounds[index].StageId)
            throw new ArgumentException("The round plan does not match its slot.", nameof(round));
        var next = this with { Rounds = Rounds.SetItem(index, round), Fingerprint = string.Empty };
        return next with { Fingerprint = OfficialSeriesFingerprints.Plan(next) };
    }

    public int IndexOf(StageId stageId)
    {
        for (var i = 0; i < Rounds.Length; i++)
            if (Rounds[i].StageId == stageId) return i;
        return -1;
    }

    public OfficialSeriesRoundPlan? RoundAt(int index) =>
        index >= 0 && index < Rounds.Length ? Rounds[index] : null;
}

internal static class OfficialSeriesFingerprints
{
    /// <summary>
    /// Canonical plan projection. ImmutableDictionary enumeration order is not guaranteed across
    /// processes, so lifecycle tokens are sorted; every other member is a scalar or ordered array.
    /// </summary>
    internal static string Plan(OfficialSeriesPlan plan) =>
        OfficialCareerStore.PayloadFingerprint(new
        {
            plan.Version, plan.EventId, plan.ContentVersion, plan.RulesVersion, plan.Content,
            Rounds = plan.Rounds.Select(round => new
            {
                round.Index,
                round.StageId,
                round.Title,
                round.Venue,
                Execution = Canonical(round.Execution),
                Dispatch = round.Dispatch is null ? null : Canonical(round.Dispatch),
                round.SelectedCarAssetId,
                round.BoundAtUtc,
                round.ContentSha256
            }).ToArray()
        });

    private static object Canonical(ExecutionProfile execution) =>
        execution.Rules is not null ? new { Profile = CanonicalLegacy(execution), execution.GridMode, execution.Rules }
            : execution.GridMode == LMUPowerPack.Lmu.LmuGridMode.SeasonPreset ? CanonicalLegacy(execution)
            : new { Profile = CanonicalLegacy(execution), execution.GridMode };

    // Keep old season-preset plan fingerprints valid when reading existing player records.
    private static object CanonicalLegacy(ExecutionProfile execution) => new
    {
        execution.Season,
        execution.TrackAssetId,
        execution.CarAssetId,
        execution.CarClass,
        GridClasses = execution.GridClasses.IsDefault ? [] : execution.GridClasses.ToArray(),
        execution.ParticipantCountExpectation,
        Ai = new
        {
            execution.Ai.Source, execution.Ai.InitialValue, execution.Ai.EventDelta,
            execution.Ai.EffectiveValue, execution.Ai.Minimum, execution.Ai.Maximum
        },
        Sessions = execution.Sessions.IsDefault ? [] : execution.Sessions.Select(session => new
        {
            session.Kind,
            Weather = session.Weather.IsDefault ? [] : session.Weather.Select(node => new
            {
                node.Sky, node.RainChance, node.Temperature
            }).ToArray(),
            Road = new { session.Road.Rubber, session.Road.Water },
            session.Length,
            session.StartTime
        }).ToArray(),
        execution.WearMultiplier,
        Layout = new
        {
            execution.Layout.LayoutKey,
            execution.Layout.TurnCount,
            execution.Layout.Source,
            execution.Layout.RulesVersion,
            execution.Layout.RequiredTrackData
        }
    };

    private static object Canonical(DispatchProfile dispatch) => new
    {
        dispatch.ProfileVersion,
        ReviewedMapping = new
        {
            dispatch.ReviewedMapping.TrackAssetId,
            dispatch.ReviewedMapping.CarAssetId,
            dispatch.ReviewedMapping.TrackData,
            dispatch.ReviewedMapping.SceneDesc,
            dispatch.ReviewedMapping.VehicleFile,
            dispatch.ReviewedMapping.Provenance
        },
        dispatch.SaveRoot,
        dispatch.ExpectedPlayerName,
        Sessions = dispatch.Sessions.IsDefault ? [] : dispatch.Sessions.Select(session => new
        {
            session.Kind, session.ExpectedScene, session.ExpectedPlayerVehicleDisplay
        }).ToArray(),
        LifecycleTokens = dispatch.LifecycleTokens is null
            ? []
            : dispatch.LifecycleTokens.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new { pair.Key, pair.Value }).ToArray()
    };
}
