using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

// ---------------------------------------------------------------------------
// Run model for LMU automation (phase 2). A run is the unit of "user explicitly started an
// automation: launch → proven setup → collect P/Q/R → archive evidence". It is a CANDIDATE, never
// a settled result: no SafetyEngine settlement happens here (no x/corner mapping exists), and a
// DNF is never treated as final.
// ---------------------------------------------------------------------------

public enum LmuRunStatus
{
    /// <summary>RunId + request persisted; nothing mutated yet.</summary>
    Created,

    /// <summary>Launching the game (only when enabled and not already running).</summary>
    Launching,

    /// <summary>bridge.SetUpWeekendAsync in progress.</summary>
    SettingUp,

    /// <summary>Setup proven; waiting to collect Practice/Qualifying/Race in source order.</summary>
    AwaitingResult,

    /// <summary>All awaited sessions collected and archived, with no anomalies.</summary>
    EvidenceCaptured,

    /// <summary>Evidence archived but requires human review (DNF or a read-back mismatch).</summary>
    PendingReview,

    /// <summary>An active run was left behind (e.g. the app restarted mid-run); not resumable by
    /// setup, only by explicit ResumeMonitoring.</summary>
    Interrupted,

    /// <summary>The user abandoned the run.</summary>
    Abandoned,

    /// <summary>Setup failed or evidence failed closed; no candidate recorded.</summary>
    Failed,
}

public enum LmuRunSessionStatus
{
    /// <summary>Not yet collected (still to watch, or never produced).</summary>
    Pending,

    /// <summary>Result collected and evidence archived.</summary>
    Collected,

    /// <summary>Watch finished without a matching result (e.g. abandoned before it appeared).</summary>
    Missing,
}

/// <summary>Provenance of one archived result XML, after hash-match + reparse.</summary>
public sealed record LmuArchivedEvidence(
    string ArchivedPath,
    string SourcePath,
    string Sha256,
    long Length,
    DateTime ArchivedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NativeSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? NativeLoadTimestamp = null);

/// <summary>One session of the requested weekend, reduced to what resume/display need.</summary>
public sealed record LmuRunSessionRequest(SessionKind Kind, TimeSpan Length);

/// <summary>The weekend request, snapshotted so resume/display do not depend on live memory.</summary>
public sealed record LmuRunRequestSnapshot(
    string Season,
    string TrackAssetId,
    string CarAssetId,
    string CarClass,
    List<string> GridClasses,
    int ParticipantCount,
    double AiDifficulty,
    int WearMultiplier,
    List<LmuRunSessionRequest> Sessions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] LmuGridMode GridMode = LmuGridMode.SeasonPreset)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LmuRaceRules? Rules { get; init; }
}

/// <summary>One collected session's outcome plus its archived evidence.</summary>
public sealed record LmuRunSession
{
    [JsonIgnore] public LmuEvidenceFile? StandaloneEvidence { get; init; }
    public SessionKind Kind { get; init; }
    public LmuRunSessionStatus Status { get; init; }
    public LmuArchivedEvidence? Evidence { get; init; }
    public LmuSessionResult? Result { get; init; }
    public List<LmuSettingCheck> PostChecks { get; init; } = [];
    public string? Reason { get; init; }
}

/// <summary>The persisted, observable state of a single automation run.</summary>
public sealed record LmuRun
{
    public int SchemaVersion { get; init; }
    public string RunId { get; init; } = string.Empty;
    public LmuRunStatus Status { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime NotBeforeUtc { get; init; }
    public LmuRunRequestSnapshot Request { get; init; } = null!;
    public List<string> ExpectedTrackNames { get; init; } = [];
    public List<LmuRunSession> Sessions { get; init; } = [];
    public string? Detail { get; init; }

    /// <summary>The validated install directory frozen at start; resume never re-reads settings.</summary>
    public string? InstallDirectory { get; init; }

    /// <summary>The results root derived from <see cref="InstallDirectory"/> at start. Collection
    /// and resume read results only from here, never from mutable settings.</summary>
    public string? ResultsRoot { get; init; }

    /// <summary>LMU's generated weekend/save lineage, frozen for this run; never inferred from XML.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeSessionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LmuNativeLoadWindow? NativeLoadWindow { get; init; }

    /// <summary>True while the run is executing (not terminal, not interrupted); cancellation applies.</summary>
    public bool IsActive => Status is LmuRunStatus.Created or LmuRunStatus.Launching or LmuRunStatus.SettingUp or LmuRunStatus.AwaitingResult;

    /// <summary>True while the run still reserves the single-run slot: executing, or left
    /// <see cref="LmuRunStatus.Interrupted"/> awaiting an explicit resume/abandon. StartAsync
    /// refuses while this is true.</summary>
    public bool IsUnresolved => IsActive || Status == LmuRunStatus.Interrupted;
}
