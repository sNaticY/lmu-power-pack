using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

public sealed record OfficialSessionSetup(SessionKind Kind, ImmutableArray<LmuWeatherNode> Weather,
    LmuRoadState Road, TimeSpan Length, LmuRaceStartTime StartTime);

/// <summary>The complete explicit LMU request, not the reduced latest-run display snapshot.</summary>
public sealed record OfficialRunSetup(string Season, string TrackAssetId, string CarAssetId, string CarClass,
    ImmutableArray<string> GridClasses, int ParticipantCount, double AiDifficulty,
    ImmutableArray<OfficialSessionSetup> Sessions, int WearMultiplier,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] LmuGridMode GridMode = LmuGridMode.SeasonPreset)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LmuRaceRules? Rules { get; init; }

    internal static OfficialRunSetup Capture(LmuWeekendSetupRequest request) => new(
        request.Season!, request.TrackAssetId, request.CarAssetId, request.CarClass,
        request.GridClasses.ToImmutableArray(), request.ParticipantCount, request.AiDifficulty,
        request.Sessions.Select(s => new OfficialSessionSetup(s.Kind, s.Weather.ToImmutableArray(),
            s.Road, s.Length, s.StartTime)).ToImmutableArray(), request.WearMultiplier, request.GridMode) { Rules = request.Rules };

    internal LmuWeekendSetupRequest ToRequest() => new(Season, TrackAssetId, CarAssetId, CarClass,
        GridClasses, ParticipantCount, AiDifficulty,
        Sessions.Select(s => new LmuWeekendSession(s.Kind, s.Weather, s.Road, s.Length, s.StartTime)).ToImmutableArray(), WearMultiplier, GridMode) { Rules = Rules };

    internal bool Matches(LmuRunRequestSnapshot request) =>
        request.Season == Season && request.TrackAssetId == TrackAssetId && request.CarAssetId == CarAssetId
        && request.CarClass == CarClass && request.ParticipantCount == ParticipantCount
        && request.GridMode == GridMode && request.Rules == Rules
        && request.AiDifficulty == AiDifficulty && request.WearMultiplier == WearMultiplier
        && request.GridClasses.SequenceEqual(GridClasses)
        && request.Sessions.Select(s => (s.Kind, s.Length)).SequenceEqual(Sessions.Select(s => (s.Kind, s.Length)));
}

public sealed record OfficialCandidateResult(int FinishPosition, bool DidNotFinish, int IncidentCount,
    ImmutableArray<LmuLapResult> Laps);

/// <summary>Collection only: DNF and incidents here are NOT verified safety/finality facts.</summary>
public sealed record OfficialRunCandidate(SessionId? SessionId, SessionKind Kind, LmuRunSessionStatus Status,
    LmuArchivedEvidence? Evidence, OfficialCandidateResult? Result,
    ImmutableArray<LmuSettingCheck> PostChecks, string? Reason);

/// <summary>A checkpoint, written before latest-run promotion and before the next LMU effect.</summary>
public sealed record OfficialRunCheckpoint(LmuRunStatus Status, DateTime CreatedAtUtc, DateTime NotBeforeUtc,
    string InstallDirectory, string ResultsRoot, ImmutableArray<string> ExpectedTrackNames,
    ImmutableArray<OfficialRunCandidate> Sessions, string? Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NativeSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LmuNativeLoadWindow? NativeLoadWindow = null);

/// <summary>Its existence reserves one dispatch. Missing checkpoint means uncertainty, never permission to reload.</summary>
public sealed record OfficialRunExecution(AttemptId AttemptId, string RunId, DateTime RequestedAtUtc,
    OfficialRunSetup Setup, string SetupSha256, bool LaunchIfNotRunning, OfficialRunCheckpoint? Checkpoint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OfficialExecutionEligibility? Eligibility = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NativeSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<OfficialNativeBindingRecovery>? NativeBindingRecoveries = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OfficialConfirmedSaveLoad? ResumeLoad = null);

/// <summary>A confirmed reload of the already-bound native weekend, not a new dispatch.</summary>
public sealed record OfficialConfirmedSaveLoad(SessionId SessionId, string SaveSha256,
    string ObservationId, long NativeSessionId, LmuNativeLoadWindow LoadWindow, string Fingerprint = "")
{
    // Optional, explicit provenance for an offline identity recovery. Never substitutes
    // telemetry for XML scoring facts or claims a monitor was observed retroactively.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? IdentityRecordingId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? IdentityRecordingSha256 { get; init; }
}

/// <summary>Explicitly confirmed copy repair, not a new native identity or new result evidence.</summary>
public sealed record OfficialNativeBindingRecovery(string Version, Guid RequestId, CareerId CareerId,
    AttemptId AttemptId, string RunId, long NativeSessionId, long PriorRevision, string Source,
    string ConfirmationFingerprint, string PreviousRunFingerprint, string RestoredRunFingerprint,
    DateTime RecoveredAtUtc, string Fingerprint);

public enum OfficialReconciliationStatus
{
    NoExecution, RunMissing, LinkedRunAvailable, LatestRunReplaced, CandidateRetained, IdentityConflict
}

public sealed record OfficialRunReconciliation(OfficialReconciliationStatus Status, OfficialRunExecution? Execution);
