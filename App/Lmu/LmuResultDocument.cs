// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuResultDocument.cs
// SessionKind is now LMUPowerPack.Domain.SessionKind; a GameVersion field is added for provenance,
// and the Lap@et doc is corrected (et is the lap *start*, not the end). No licence file in source; reuse authorised.

using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

/// <summary>
/// One parsed LMU (rFactor 2 lineage) result XML, reduced to the facts this app
/// consumes. Two distinct consumers justify keeping this as its own layer rather
/// than parsing straight to <see cref="LmuSessionResult"/>: the settlement mapping
/// (<see cref="LmuRaceResultMapper"/>) and the post-race cross-check that compares
/// what the game *actually* ran against the request.
/// </summary>
/// <param name="Timestamp">Header <c>TimeString</c>, the moment the session started.</param>
/// <param name="TrackVenue">Header <c>TrackVenue</c>, e.g. "Bahrain International Circuit".</param>
/// <param name="TrackEvent">Header <c>TrackEvent</c>, e.g. "8 Hours of Bahrain".</param>
/// <param name="GameVersion">Header <c>GameVersion</c>, e.g. "1.4000" — kept for evidence provenance.</param>
/// <param name="SessionTag">
/// The session block's raw element name (<c>Race</c>, <c>Practice1</c>, <c>Qualify1</c>, …).
/// Kept alongside the mapped <paramref name="SessionKind"/> because the qualifying
/// spelling is not yet confirmed against a real file; when mapping fails this is what a debug
/// page needs to show.
/// </param>
/// <param name="SessionKind">The block tag mapped to the Domain vocabulary.</param>
/// <param name="Minutes">The session's *actual* run length, which may differ from what was asked for.</param>
/// <param name="Player">The <c>isPlayer="1"</c> driver, or null if the file has none (all-AI session).</param>
public sealed record LmuResultDocument(
    DateTime Timestamp,
    string TrackVenue,
    string TrackEvent,
    string GameVersion,
    string SessionTag,
    SessionKind? SessionKind,
    double? Minutes,
    LmuDriver? Player);

/// <param name="ClassPosition">
/// Position within the car's own class. LMU quick races are multi-class by default,
/// so this — not <paramref name="Position"/> — is what settlement uses.
/// </param>
/// <param name="FinishStatus">Observed values: "Finished Normally", "DNF", "None".</param>
public sealed record LmuDriver(
    string Name,
    string VehName,
    string VehFile,
    string CarClass,
    string CarType,
    int Position,
    int ClassPosition,
    int GridPos,
    int ClassGridPos,
    string FinishStatus,
    int LapsCompleted,
    int Pitstops,
    TimeSpan? BestLapTime,
    IReadOnlyList<LmuLap> Laps,
    IReadOnlyList<LmuIncident> Incidents,
    IReadOnlyList<LmuTrackLimit> TrackLimits)
{
    // UI must distinguish a reported zero from the parser's legacy missing-value default.
    public int? ReportedLapsCompleted { get; init; }
}

/// <param name="Number">The <c>num</c> attribute; 1-based, and the out-lap counts as lap 1.</param>
/// <param name="ElapsedTime">
/// The <c>et</c> attribute — elapsed session time at the moment the lap <em>started</em>, not the
/// time it ended. This is what turns the flat incident stream into per-lap windows.
/// </param>
/// <param name="LapTime">
/// The element's own text, or null when it reads <c>--.----</c> (out-laps, in-laps and
/// laps cut short by the chequered flag). A lap with no time still consumes an
/// <paramref name="ElapsedTime"/> window, so it is kept rather than dropped here.
/// </param>
public sealed record LmuLap(int Number, double ElapsedTime, TimeSpan? LapTime);

/// <param name="ElapsedTime">The <c>et</c> attribute, matched against lap windows.</param>
/// <param name="Text">
/// Full incident text, e.g. <c>Sample Driver(0) reported contact (528.46) with Immovable</c>.
/// The stream holds every car's incidents, so the driver name prefix is the only
/// thing distinguishing the player's.
/// </param>
public sealed record LmuIncident(double ElapsedTime, string Text);

/// <param name="Resolution">
/// The element text: "No Further Action", "Warning" or "Invalid Lap Cut Track".
/// The overwhelming majority are "No Further Action", which is the game explicitly
/// declining to act — see <see cref="LmuRaceResultMapper"/> for why that matters.
/// </param>
public sealed record LmuTrackLimit(double ElapsedTime, string Driver, string Resolution);
