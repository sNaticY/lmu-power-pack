using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.SaveRefresh;

internal static class LmuSaveVersions
{
    internal const string RulesVersion = "lmu-save-match-v1";
    internal const int SupportedSaveVersion = 18;
}

internal enum LmuSaveCategory
{
    RaceWeekend,
    Backup
}

internal enum LmuSaveIssueKind
{
    // Envelope / reader corruption.
    InputTooLarge,
    InvalidUtf8,
    InvalidEnvelope,
    UnknownEnvelopeField,
    MissingSignature,
    InvalidSignature,
    Base64Invalid,
    CompressedSizeMismatch,
    UncompressedSizeMismatch,
    DecompressedTooLarge,
    ZlibInvalid,
    JsonInvalid,
    JsonTooDeep,
    DuplicateJsonProperty,
    UnsupportedSaveVersion,

    // Field presence / shape.
    MissingField,
    InvalidField,

    // Scanner / enumeration.
    MissingRoot,
    MissingCategory,
    CategoryNotDirectory,
    UnexpectedDirectoryEntry,
    ReparsePoint,
    AccessDenied,
    IoError,
    FileTooLarge,
    FileChangedDuringScan,
    SetChangedDuringScan,

    // Matcher.
    MissingBaseline,
    IncompleteBaseline,
    BaselineAfterAttemptStart,
    IncompleteSnapshot,
    CorruptSnapshot,
    MissingMapping,
    MissingMatchInput,
    IncompleteCandidate,
    ConflictingCandidate,
    CorruptCandidate,
    AmbiguousCandidates
}

internal static class LmuSaveIssuePolicy
{
    internal static bool IsCorrupt(LmuSaveIssueKind kind) => kind is
        LmuSaveIssueKind.InputTooLarge
        or LmuSaveIssueKind.InvalidUtf8
        or LmuSaveIssueKind.InvalidEnvelope
        or LmuSaveIssueKind.UnknownEnvelopeField
        or LmuSaveIssueKind.MissingSignature
        or LmuSaveIssueKind.InvalidSignature
        or LmuSaveIssueKind.Base64Invalid
        or LmuSaveIssueKind.CompressedSizeMismatch
        or LmuSaveIssueKind.UncompressedSizeMismatch
        or LmuSaveIssueKind.DecompressedTooLarge
        or LmuSaveIssueKind.ZlibInvalid
        or LmuSaveIssueKind.JsonInvalid
        or LmuSaveIssueKind.JsonTooDeep
        or LmuSaveIssueKind.DuplicateJsonProperty
        or LmuSaveIssueKind.UnsupportedSaveVersion
        or LmuSaveIssueKind.CorruptSnapshot
        or LmuSaveIssueKind.CorruptCandidate;

    internal static bool IsIncomplete(LmuSaveIssueKind kind) => kind is
        LmuSaveIssueKind.MissingRoot
        or LmuSaveIssueKind.MissingCategory
        or LmuSaveIssueKind.CategoryNotDirectory
        or LmuSaveIssueKind.UnexpectedDirectoryEntry
        or LmuSaveIssueKind.ReparsePoint
        or LmuSaveIssueKind.AccessDenied
        or LmuSaveIssueKind.IoError
        or LmuSaveIssueKind.FileTooLarge
        or LmuSaveIssueKind.FileChangedDuringScan
        or LmuSaveIssueKind.SetChangedDuringScan
        or LmuSaveIssueKind.MissingBaseline
        or LmuSaveIssueKind.IncompleteBaseline
        or LmuSaveIssueKind.BaselineAfterAttemptStart
        or LmuSaveIssueKind.IncompleteSnapshot
        or LmuSaveIssueKind.MissingMapping
        or LmuSaveIssueKind.MissingMatchInput
        or LmuSaveIssueKind.IncompleteCandidate
        or LmuSaveIssueKind.ConflictingCandidate
        or LmuSaveIssueKind.InvalidField;
}

internal sealed record LmuSaveIssue(LmuSaveIssueKind Kind, string Path, string Detail)
{
    internal bool IsCorrupt => LmuSaveIssuePolicy.IsCorrupt(Kind);
    internal bool IsIncomplete => LmuSaveIssuePolicy.IsIncomplete(Kind);
}

/// <summary>Extracted save fields. Missing/unknown values stay null; none are replaced with zero.</summary>
internal sealed record LmuSaveObservation(
    int SaveVersion,
    long? UniqueSessionId,
    int? CurrentSession,
    int? SessionState,
    bool? SessionFinished,
    double? SessionET,
    string? SceneDescription,
    string? PlayerVehicleDisplay,
    ImmutableArray<string> Grid,
    double? RaceTimeMinutes,
    double? QualifyingLengthMinutes,
    double? PracticeLengthMinutes,
    double? RaceLength,
    double? RaceFinishCriteria,
    int? Opponents,
    double? RaceTimerSeconds,
    int? NumQualSessions,
    int? NumRaceSessions,
    int? DriversPerVehicleAi,
    int? DriversPerVehiclePlayer,
    int? AiVehicleCount)
{
    internal TimeSpan? RemainingTime { get; init; }
    internal int? OverallPosition { get; init; }
    internal int? ClassPosition { get; init; }
    internal int? CompletedLaps { get; init; }
    internal TimeSpan? BestLap { get; init; }

    internal bool IsMidSessionCandidate =>
        SessionFinished == false && SessionET is { } et && double.IsFinite(et) && et > 0;

    internal double? DurationMinutesFor(SessionKind kind) => kind switch
    {
        SessionKind.Race => RaceTimeMinutes,
        SessionKind.Qualifying => QualifyingLengthMinutes,
        SessionKind.Practice => PracticeLengthMinutes,
        _ => null
    };
}

internal sealed record LmuSaveReadResult(
    LmuSaveObservation? Save,
    ImmutableArray<LmuSaveIssue> Issues)
{
    /// <summary>Validated bounded inner JSON; never written back to a game file.</summary>
    internal string? InnerJson { get; init; }
    internal bool IsCorrupt => !Issues.IsDefaultOrEmpty && Issues.Any(issue => issue.IsCorrupt);
    internal bool IsUsable => Save is not null && !IsCorrupt;
}

internal sealed record LmuSaveEntry(
    string Name,
    LmuSaveCategory Category,
    string AbsolutePath,
    string Sha256,
    long Length,
    DateTimeOffset LastWriteTimeUtc,
    LmuSaveObservation? Save,
    ImmutableArray<LmuSaveIssue> Issues)
{
    internal bool HasCorruptIssues => !Issues.IsDefaultOrEmpty && Issues.Any(issue => issue.IsCorrupt);
    internal bool HasIncompleteIssues => !Issues.IsDefaultOrEmpty && Issues.Any(issue => issue.IsIncomplete);
    internal bool IsUsable => Save is not null && !HasCorruptIssues;
    internal bool IsMidSession =>
        Save is { SessionFinished: false, SessionET: { } et } && double.IsFinite(et) && et > 0;
}

internal enum LmuSaveScanStatus
{
    Complete,
    CompleteEmpty,
    Incomplete,
    Corrupt
}

internal sealed record LmuSaveScanResult(
    string RootPath,
    LmuSaveScanStatus Status,
    DateTimeOffset ScannedAtUtc,
    DateTimeOffset CompletedAtUtc,
    ImmutableArray<LmuSaveEntry> Entries,
    ImmutableArray<LmuSaveIssue> Issues,
    string SetDigest)
{
    internal bool IsComplete => Status is LmuSaveScanStatus.Complete or LmuSaveScanStatus.CompleteEmpty;
    internal bool IsEmpty => Entries.IsDefaultOrEmpty;
}

internal sealed record LmuSaveBaselineEntry(
    string Name,
    LmuSaveCategory Category,
    string AbsolutePath,
    string Sha256,
    long Length,
    DateTimeOffset LastWriteTimeUtc);

internal sealed record LmuSaveBaseline(
    string RootPath,
    DateTimeOffset CapturedAtUtc,
    ImmutableArray<LmuSaveBaselineEntry> Entries,
    string SetDigest,
    string RulesVersion)
{
    internal bool IsComplete =>
        CapturedAtUtc != default
        && CapturedAtUtc.Offset == TimeSpan.Zero
        && !string.IsNullOrWhiteSpace(RootPath)
        && !string.IsNullOrWhiteSpace(SetDigest);
}

internal enum LmuSaveMatchOutcome
{
    UniqueMatch,
    NoMatch,
    Ambiguous,
    Incomplete,
    Corrupt
}

internal enum LmuSaveCandidateClass
{
    Eligible,
    BackupCategory,
    BaselineUnchanged,
    NotMidSession,
    OutsideTimeWindow,
    ConflictingTimestamp,
    CorruptOrUnreadable,
    MissingNecessaryField,
    ConflictingMetadata,
    SceneMismatch,
    VehicleMismatch,
    DurationMismatch,
    NativeSessionMismatch,
    SessionKindMismatch
}

internal sealed record LmuSaveCandidateAssessment(
    string Name,
    LmuSaveCategory Category,
    LmuSaveCandidateClass Classification,
    string Reason);

internal sealed record LmuSaveContinuation(string RetainedSha256, double RetainedElapsedTime,
    DateTime? ResumeCompletedAtUtc, ImmutableArray<string> EarlierCheckpointHashes);

internal sealed record LmuSaveMatchInput(
    string AttemptId,
    string SessionId,
    SessionKind Kind,
    DateTimeOffset AttemptStartedAtUtc,
    LmuSaveBaseline? Baseline,
    LmuSaveScanResult? Snapshot,
    string ExpectedScene,
    string ExpectedPlayerVehicleDisplay,
    double ExpectedDurationMinutes,
    string MappingProfileVersion,
    string FrozenConfigDigest,
    string? ExpectedCarAssetId = null,
    long? ExpectedNativeSessionId = null,
    LmuSaveContinuation? Continuation = null);

internal sealed record LmuSaveMatchResult(
    LmuSaveMatchOutcome Outcome,
    LmuSaveEntry? Matched,
    ImmutableArray<LmuSaveCandidateAssessment> Assessments,
    string Reason,
    string? MatchedFingerprint,
    string? SnapshotDigest,
    string? BaselineFingerprint,
    string? MappingProfileVersion,
    string? FrozenConfigDigest,
    ImmutableArray<LmuSaveIssue> Issues)
{
    internal bool CanSaveProgress => Outcome == LmuSaveMatchOutcome.UniqueMatch;
    internal bool CanConfirmFinalDnf => Outcome == LmuSaveMatchOutcome.NoMatch;
    internal bool IsComplete => Outcome is LmuSaveMatchOutcome.UniqueMatch
        or LmuSaveMatchOutcome.NoMatch
        or LmuSaveMatchOutcome.Ambiguous;
}

internal static class LmuSaveFingerprints
{
    internal static string Entry(LmuSaveEntry entry) => Hash(
        $"{entry.Category}|{entry.Name}|{entry.Sha256}|{entry.Length}|{entry.LastWriteTimeUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");

    internal static string Entry(LmuSaveBaselineEntry entry) => Hash(
        $"{entry.Category}|{entry.Name}|{entry.Sha256}|{entry.Length}|{entry.LastWriteTimeUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");

    internal static string Set(IEnumerable<LmuSaveEntry> entries)
    {
        var lines = entries
            .OrderBy(entry => entry.Category)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry =>
                $"{entry.Category}|{entry.Name}|{entry.Sha256}|{entry.Length}|{entry.LastWriteTimeUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}");
        return Hash(string.Join('\n', lines));
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
