using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

public sealed record OfficialSafetyLedgerEntry(SessionId SessionId, SettledSession Settlement);

/// <summary>A single authoritative formal-career snapshot, separate from draft schema v1.</summary>
public sealed record OfficialCareerSnapshot
{
    public required CareerState Career { get; init; }
    public required SafetyState Safety { get; init; }
    public CareerEntry? Entry { get; init; }
    public ImmutableArray<OfficialSafetyLedgerEntry> SafetyLedger { get; init; } = [];
    public OfficialAttemptBinding? ActiveBinding { get; init; }
    public OfficialRunExecution? ActiveExecution { get; init; }
    public ImmutableArray<OfficialReviewCase> Reviews { get; init; } = [];
    public long Revision { get; init; }
    /// <summary>Explicit marker for isolated fixture careers. Old snapshots default to false.</summary>
    public bool SyntheticFixture { get; init; }
    /// <summary>Frozen synthetic goal predicates; present only while their attempt is active.</summary>
    public OfficialSyntheticGoalPlan? SyntheticGoalPlan { get; init; }
    /// <summary>Committed synthetic settlement receipts; separate from B1 review state.</summary>
    public ImmutableArray<OfficialSettlementRecord> Settlements { get; init; } = [];
    /// <summary>Persisted S3 control/finality state; deliberately separate from reviews and settlements.</summary>
    internal OfficialFinalityState? Finality { get; init; }
    /// <summary>Optional schema-2 verified settlement envelope; omitted for legacy/synthetic snapshots.</summary>
    internal OfficialVerifiedState? Verified { get; init; }
    /// <summary>
    /// Frozen multi-round series plan for the active attempt. Present only for championship content;
    /// legacy single-event snapshots omit it and keep their exact serialized shape.
    /// </summary>
    public OfficialSeriesPlan? SeriesPlan { get; init; }
    internal ImmutableArray<OfficialStarAward>? StarAwards { get; init; }
    /// <summary>Schema the snapshot was read from; writes never downgrade it.</summary>
    internal int SchemaVersion { get; init; } = 1;
}

// Lists instead of dictionaries with complex domain keys keep the disk format explicit.
internal sealed record OfficialCareerFile(
    int SchemaVersion, long Revision, CareerId CareerId, LicenseGrade Grade, bool OwnershipConfirmed,
    FrozenOwnership Owned, ImmutableArray<StableGoalId> ClaimedGoals,
    ImmutableArray<OfficialParticipation> Participation, ImmutableArray<OfficialResult> Results,
    ImmutableArray<OfficialStageRecord> Stages, ActiveAttempt? ActiveAttempt,
    SafetyState Safety, ImmutableArray<OfficialSafetyLedgerEntry> SafetyLedger,
    OfficialAttemptBinding? ActiveBinding, OfficialRunExecution? ActiveExecution = null,
    ImmutableArray<OfficialReviewCase> Reviews = default, bool SyntheticFixture = false,
    OfficialSyntheticGoalPlan? SyntheticGoalPlan = null,
    ImmutableArray<OfficialSettlementRecord> Settlements = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OfficialFinalityState? Finality = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OfficialVerifiedState? Verified = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CareerEntry? Entry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OfficialSeriesPlan? SeriesPlan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<OfficialStarAward>? StarAwards = null)
{
    public static OfficialCareerFile From(OfficialCareerSnapshot s) => new(
        WriteSchemaVersion(s), s.Revision, s.Career.Id, s.Career.Grade,
        s.Career.OwnershipConfirmed,
        new FrozenOwnership(Sort(s.Career.Owned.Dlc), Sort(s.Career.Owned.Cars), Sort(s.Career.Owned.Tracks),
            Sort(s.Career.Owned.Seasons), Sort(s.Career.Owned.ContentLicenses)),
        s.Career.ClaimedGoals.OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray(),
        s.Career.Participation.Select(p => new OfficialParticipation(p.Key, p.Value)).ToImmutableArray(),
        s.Career.Results.Select(p => new OfficialResult(p.Key, p.Value)).ToImmutableArray(),
        s.Career.Stages.Select(p => new OfficialStageRecord(p.Key, p.Value.Participation, p.Value.Result)).ToImmutableArray(),
        s.Career.ActiveAttempt, s.Safety, s.SafetyLedger, s.ActiveBinding, s.ActiveExecution, s.Reviews,
        s.SyntheticFixture, s.SyntheticGoalPlan, s.Settlements, s.Finality, s.Verified, s.Entry, s.SeriesPlan, s.StarAwards);

    /// <summary>
    /// Schema 2 is written only for S3 state (eligibility/finality) or when a schema-2 snapshot is
    /// already being updated. Legacy careers keep writing schema 1 without a load-time rewrite.
    /// </summary>
    private static int WriteSchemaVersion(OfficialCareerSnapshot snapshot) =>
        snapshot.SchemaVersion >= 2
        || snapshot.ActiveExecution?.Eligibility is not null
        || snapshot.Finality is not null
        || snapshot.Verified is not null
        || snapshot.SeriesPlan is not null
            ? 2
            : 1;

    public OfficialCareerSnapshot ToSnapshot() => new()
    {
        Revision = Revision,
        SchemaVersion = SchemaVersion,
        Career = new CareerState
        {
            Id = CareerId, Grade = Grade, OwnershipConfirmed = OwnershipConfirmed,
            Owned = Ownership.Of(Owned.Dlc, Owned.Cars, Owned.Tracks, Owned.Seasons, Owned.ContentLicenses),
            ClaimedGoals = ClaimedGoals.ToImmutableHashSet(),
            Participation = Participation.ToImmutableDictionary(p => p.EventId, p => p.State),
            Results = Results.ToImmutableDictionary(p => p.EventId, p => p.State),
            Stages = Stages.ToImmutableDictionary(p => p.StageId, p => new StageRecord(p.Participation, p.Result)), ActiveAttempt = ActiveAttempt
        },
        Safety = Safety with { History = Safety.History.ToImmutableArray() },
        SafetyLedger = SafetyLedger, ActiveBinding = ActiveBinding, ActiveExecution = ActiveExecution,
        Reviews = Reviews.IsDefault ? [] : Reviews, SyntheticFixture = SyntheticFixture,
        SyntheticGoalPlan = SyntheticGoalPlan,
        Settlements = Settlements.IsDefault ? [] : Settlements,
        Finality = Finality,
        Verified = Verified,
        Entry = Entry,
        SeriesPlan = SeriesPlan,
        StarAwards = StarAwards
    };

    private static ImmutableArray<string> Sort(IEnumerable<string> values) =>
        values.OrderBy(v => v, StringComparer.Ordinal).ToImmutableArray();
}

internal sealed record OfficialParticipation(EventId EventId, ParticipationState State);
internal sealed record OfficialResult(EventId EventId, ResultState State);
internal sealed record OfficialStageRecord(StageId StageId, ParticipationState Participation, ResultState Result);
