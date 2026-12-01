using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.RealFacts;

/// <summary>Independent version for the real observed-facts pipeline; never the review/settlement version.</summary>
internal static class RealFactsVersions
{
    internal const string ReaderVersion = "lmu-real-facts-v1";
}

/// <summary>
/// Explicitly configured layout facts. <see cref="RequiredTrackData"/> is the exact XML
/// <c>RaceResults/TrackData</c> value this configuration was reviewed against; an unverified
/// layout must never be inferred from the venue or event name.
/// </summary>
internal sealed record TrackLayoutFacts(
    string LayoutKey,
    int TurnCount,
    string Source,
    string RulesVersion,
    string RequiredTrackData,
    string? TrackAssetId = null);

internal static class RealTrackLayouts
{
    internal const string MonzaGrandPrixSource = "manual-review:monza-gp-11-turns";

    /// <summary>
    /// The reviewed Monza GP value of 11 turns. The caller must still supply the exact XML
    /// <c>TrackData</c> from the file being read; this factory does not guess a venue or asset.
    /// </summary>
    internal static TrackLayoutFacts MonzaGrandPrix11(string requiredTrackData)
    {
        if (string.IsNullOrWhiteSpace(requiredTrackData))
            throw new ArgumentException("An explicit XML TrackData match value is required.", nameof(requiredTrackData));
        return new("monza-gp", 11, MonzaGrandPrixSource, RealFactsVersions.ReaderVersion,
            requiredTrackData.Trim());
    }
}

internal enum RealFactsIssue
{
    MissingRoot,
    MissingResults,
    DuplicateStructure,
    AmbiguousSession,
    UnknownSessionKind,
    MissingStream,
    UnsupportedEventStructure,
    MissingPlayer,
    AmbiguousPlayer,
    DuplicateDriverName,
    MissingLapCount,
    InvalidLapCount,
    LapCountMismatch,
    InvalidLapNumber,
    DuplicateLapNumber,
    NonContiguousLapNumbers,
    MissingLapStart,
    InvalidLapStart,
    NonMonotonicLapStart,
    InvalidEventTime,
    UnknownIncidentKind,
    UnknownTrackLimitResolution,
    UnattributedEvent,
    MissingLayout,
    InvalidLayout,
    MissingTrackData,
    LayoutMismatch
}

internal sealed record RealXmlAttribute(string Name, string Value);

/// <summary>One observed <c>Lap</c> node. Missing/invalid starts stay null; they are never replaced by 0.</summary>
internal sealed record RealLapFacts(
    int? Number,
    double? StartElapsedTime,
    string? RawElapsedTime,
    TimeSpan? LapTime,
    string? RawLapTime);

internal enum RealXKind
{
    Contact,
    TrackLimitWarning,
    TrackLimitInvalidLapCut,
    TrackLimitNoFurtherAction,
    UnknownIncident,
    UnknownTrackLimit,
    Unattributed
}

internal enum RealXDisposition
{
    Unresolved,
    BeforeFirstLap,
    AssignedLap,
    TailAfterLastLap
}

/// <summary>
/// One normalized player event, retaining the raw XML and attributes needed for later cross-file
/// de-duplication. <see cref="X"/> is null when the event cannot be counted as a known x.
/// </summary>
internal sealed record RealXEvent(
    RealXKind Kind,
    int? X,
    double? ElapsedTime,
    string? RawElapsedTime,
    int SourceOrdinal,
    string ElementName,
    string RawText,
    string RawXml,
    ImmutableArray<RealXmlAttribute> Attributes,
    string? AttributedDriver,
    int? AssignedLapNumber,
    RealXDisposition Disposition)
{
    internal string? ContactVehicle { get; init; }
}

/// <summary>Presence-aware XML observation. Issues never turn missing values into zero/default facts.</summary>
internal sealed record RealSessionObservation(
    string ReaderVersion,
    string EvidenceSha256,
    long EvidenceLength,
    SessionKind? Kind,
    string? SessionTag,
    string? PlayerName,
    string? TrackVenue,
    string? TrackEvent,
    string? TrackData,
    int? LapsCompletedField,
    ImmutableArray<RealLapFacts> Laps,
    ImmutableArray<RealXEvent> XEvents,
    ImmutableArray<RealFactsIssue> Issues,
    ImmutableArray<string> DriverNames);

internal sealed record RealLayoutMatch(
    bool IsMatch,
    string? ExpectedTrackData,
    string? ObservedTrackData);

/// <summary>
/// In-memory observed session facts plus the ordered safety records produced from an explicitly
/// matched layout. This is observation provenance, not settlement authorization.
/// </summary>
internal sealed record RealSessionFacts(
    string ReaderVersion,
    string EvidenceSha256,
    long EvidenceLength,
    SessionKind? Kind,
    string? SessionTag,
    string? PlayerName,
    string? TrackVenue,
    string? TrackEvent,
    string? TrackData,
    int? LapsCompletedField,
    int CompletedLapCount,
    ImmutableArray<RealLapFacts> Laps,
    ImmutableArray<RealXEvent> XEvents,
    TrackLayoutFacts? Layout,
    RealLayoutMatch LayoutMatch,
    ImmutableArray<SafetyRecord> SafetyRecords,
    ImmutableArray<RealFactsIssue> Issues,
    FactSource Source = FactSource.VerifiedLmu)
{
    /// <summary>
    /// Ready means the observed structure, attribution, x vocabulary and explicit layout all
    /// verified. Any issue fails closed; practice facts are still readable but remain the caller's
    /// responsibility to keep out of settlement.
    /// </summary>
    public bool IsReady =>
        !Issues.IsDefault && Issues.IsEmpty
        && !SafetyRecords.IsDefault
        && LayoutMatch is { IsMatch: true }
        && Kind is not null;

    /// <summary>
    /// Explicit conversion only. Session identity and finality are caller decisions; P1 never
    /// infers a final DNF or appends its extra x.
    /// </summary>
    internal SessionSafetyFacts ToSafetyFacts(SessionId sessionId, bool hasFinalDnf)
    {
        if (!IsReady || Kind is null)
            throw new InvalidOperationException("Real session facts are not ready for safety records.");
        return new SessionSafetyFacts
        {
            SessionId = sessionId,
            Kind = Kind.Value,
            Records = SafetyRecords,
            HasFinalDnf = hasFinalDnf,
            Source = Source
        };
    }
}
