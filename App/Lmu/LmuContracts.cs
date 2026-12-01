using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

// ---------------------------------------------------------------------------
// The LMU adapter's contract, adapted from the old ISimulatorBridge (commit 2bb5209):
//   src\AceCareer.Application\Racing\ISimulatorBridge.cs
// Contract DTOs are renamed to Lmu* and the old Simulator enum is dropped (this product
// is LMU-only). No licence file in source; reuse authorised by owner.
// ---------------------------------------------------------------------------

/// <summary>
/// Drives Le Mans Ultimate's own automation — set a weekend up, then wait for the result it
/// writes out. This is the inbound port the App's coordinator (phase 2) will call; it is
/// deliberately <em>not</em> the old <c>ISimulatorBridge</c>, and there is no ACC implementation.
/// </summary>
public interface ILmuBridge
{
    /// <summary>Stable simulator identifier, for the evidence/provenance header.</summary>
    string SimulatorId { get; }

    /// <summary>Whether the game is reachable right now, and what it reports about itself.</summary>
    Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Configures and loads a race weekend and returns its step/read-back trail. The bridge reports
    /// the game's configuration facts and only stops on steps needed to reach a loaded weekend; it
    /// does not decide whether a reported check is acceptable. The coordinator's six KeyChecks
    /// ("Season", "Track", "Car", "Length", "Sessions", "AI difficulty") fail when a row is
    /// missing, Mismatch or Unverified; Weather/Road/Participants rows are informational.
    /// </summary>
    Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken);

    /// <summary>Production persists the identity from the one official-equivalent generate response
    /// before loadGame. Configuration/loading is REST-primary; only final Drive belongs to the player.</summary>
    Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken,
        Func<long, CancellationToken, Task>? persistNativeIdentity) => SetUpWeekendAsync(request, cancellationToken);

    /// <summary>
    /// Waits for LMU to publish a result matching <paramref name="expectation"/>. Deliberately has
    /// no timeout — the player may take any amount of real time to drive. Cancellation is the
    /// escape hatch, wired to "enter manually"/"abandon".
    /// </summary>
    Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken cancellationToken);
}

/// <summary>Whether the game is up. "Up" includes answering an error status from the menus.</summary>
public sealed record LmuSimulatorStatus(bool Running, string Detail);

/// <summary>
/// A weekend setup request. <paramref name="Season"/> is load-bearing for LMU and must be set
/// first. <paramref name="ParticipantCount"/> is the expected opponent count (excluding the player),
/// not an arbitrary size instruction. <paramref name="GridMode"/> selects the game's grid preset.
/// </summary>
public sealed record LmuRaceRules(int FuelMultiplier, int TyreMultiplier, bool PrivateQualifying, int FormationLap)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeScale { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => FuelMultiplier is >= 1 and <= 3 && TyreMultiplier is >= 1 and <= 3
        && FormationLap is >= 0 and <= 4 && (TimeScale is null or >= 1 and <= 60);
}

public sealed record LmuWeekendSetupRequest(
    string? Season,
    string TrackAssetId,
    string CarAssetId,
    string CarClass,
    IReadOnlyList<string> GridClasses,
    int ParticipantCount,
    double AiDifficulty,
    IReadOnlyList<LmuWeekendSession> Sessions,
    int WearMultiplier = 1,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    LmuGridMode GridMode = LmuGridMode.SeasonPreset,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Solo = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LmuRaceRules? Rules { get; init; }
}

/// <summary>
/// The bridge's result: whether the chain reached a loaded weekend, plus the step and read-back
/// trail. <see cref="Ok"/> is the bridge's chain outcome, not a verdict on every check. The
/// coordinator applies the six KeyChecks ("Season", "Track", "Car", "Length", "Sessions",
/// "AI difficulty") as hard requirements; Weather/Road/Participants rows are report-only.
/// </summary>
public sealed record LmuWeekendSetupReport(
    bool Ok,
    IReadOnlyList<LmuSetupStep> Steps,
    IReadOnlyList<LmuSettingCheck> Checks,
    IReadOnlyList<string>? ResolvedTrackNames = null,
    long? NativeSessionId = null,
    LmuNativeLoadWindow? NativeLoadWindow = null);

/// <summary>A locally observed load of a known native weekend, not a global weekend timestamp.</summary>
public sealed record LmuNativeLoadWindow(DateTime StartedAtUtc, DateTime CompletedAtUtc)
{
    public bool Contains(DateTime xmlHeader) => xmlHeader != DateTime.MinValue
        && xmlHeader.ToUniversalTime() >= StartedAtUtc.AddSeconds(-1)
        && xmlHeader.ToUniversalTime() <= CompletedAtUtc.AddSeconds(1);
}

/// <summary>One attempted chain step, in order.</summary>
public sealed record LmuSetupStep(string Name, bool Ok, string Detail);

/// <summary>
/// One "we asked for X, the game says Y" comparison produced by the bridge. It records a fact,
/// not a pass/fail decision: the coordinator treats the six KeyChecks ("Season", "Track", "Car",
/// "Length", "Sessions", "AI difficulty") as hard requirements and fails setup on a missing,
/// Mismatch or Unverified row. Weather/Road/Participants remain report-only review rows.
/// </summary>
public sealed record LmuSettingCheck(string Name, string Expected, string Actual, LmuCheckStatus Status);

public enum LmuCheckStatus
{
    /// <summary>Read back from the game and equal to what was requested.</summary>
    Verified,

    /// <summary>Read back from the game and different from what was requested.</summary>
    Mismatch,

    /// <summary>
    /// Could not be read back. Never report this as Verified — an HTTP 200 from a write is not
    /// evidence the value took.
    /// </summary>
    Unverified,
}

/// <summary>Which session's result to wait for, and a floor on when it may have been written.</summary>
public sealed record LmuSessionExpectation(
    SessionKind Kind,
    string TrackAssetId,
    string CarAssetId,
    TimeSpan Length,
    DateTime NotBefore,
    IReadOnlyList<string>? ExpectedTrackNames = null,
    string? ResultsRoot = null,
    long? NativeSessionId = null,
    IReadOnlyList<DateTime>? KnownNativeLoadTimestamps = null,
    LmuNativeLoadWindow? NativeLoadWindow = null,
    bool CheckOnce = false);

/// <summary>One lap's outcome: its time and whether it was clean (no violation).</summary>
public readonly record struct LmuLapResult(TimeSpan LapTime, bool IsClean);

/// <summary>
/// The inbound result of one session, mapped from the parsed LMU result document.
/// Note: no x/corner facts are derived here — those are the safety engine's, supplied separately.
/// </summary>
public sealed record LmuSessionResult(
    int FinishPosition,
    bool DidNotFinish,
    int IncidentCount,
    IReadOnlyList<LmuLapResult> Laps);

/// <summary>
/// Provenance of the result file the session was collected from. Carries enough to let phase 2
/// archive and reparse the exact bytes: the original path plus a SHA-256 over the bytes the
/// watcher actually parsed, the file size and last-write time, and the header facts that are not
/// otherwise recoverable without re-reading (game version, session tag, header timestamp).
/// </summary>
public sealed record LmuEvidenceFile(
    string Path,
    long Length,
    DateTime LastWriteTimeUtc,
    string Sha256,
    string GameVersion,
    string SessionTag,
    DateTime HeaderTimestamp,
    long? NativeSessionId = null);

/// <summary>
/// A collected session: the mapped result, the post-race read-backs, and the evidence file
/// provenance. The raw parsed document is not retained here on purpose — the evidence record
/// (path + hash + size + write time) is sufficient to re-read and reparse the exact bytes in
/// phase 2, and keeping the parse out keeps this DTO serialisation-safe.
/// </summary>
public sealed record LmuCollectedSession(
    LmuSessionResult Result,
    IReadOnlyList<LmuSettingCheck> PostChecks,
    LmuEvidenceFile Evidence);
