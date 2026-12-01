// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuRaceResultMapper.cs
// RaceResult/LapResult become LmuSessionResult/LmuLapResult; ToRaceResult becomes ToSessionResult.
// No licence file in source; reuse authorised.

namespace LMUPowerPack.Lmu;

/// <summary>
/// Turns a parsed LMU result into a <see cref="LmuSessionResult"/>.
/// Separate from <see cref="LmuResultParser"/> because the parser reports what the file
/// says, while everything here is an interpretation of it — the two rot at different rates.
/// </summary>
public static class LmuRaceResultMapper
{
    /// <summary>
    /// The game explicitly declining to act on a track-limits event. It dominates the stream
    /// (60 of 63 across the sample set), so counting it as a violation would make a clean lap
    /// practically unreachable.
    /// </summary>
    private const string NoFurtherAction = "No Further Action";

    /// <summary>Observed <c>FinishStatus</c> for a retirement; "None" means the entry never scored.</summary>
    private const string DnfStatus = "DNF";

    public static LmuSessionResult ToSessionResult(LmuResultDocument document)
    {
        var player = document.Player
            ?? throw new InvalidOperationException(
                "Result file contains no isPlayer=\"1\" driver; it is not a session the player drove.");

        return new LmuSessionResult(
            // Class position, not overall: LMU quick races are multi-class, so a class win can
            // sit behind six faster-class cars.
            FinishPosition: player.ClassPosition,
            DidNotFinish: string.Equals(player.FinishStatus, DnfStatus, StringComparison.OrdinalIgnoreCase),
            IncidentCount: player.Incidents.Count,
            Laps: BuildLaps(player));
    }

    /// <summary>
    /// Projects the flat, session-wide incident stream onto laps.
    /// <para>
    /// <b><c>Lap@et</c> is the elapsed time the lap <em>started</em>, not the time it ended</b>,
    /// so lap N owns the half-open window [its own <c>et</c>, the next lap's <c>et</c>).
    /// </para>
    /// <para>
    /// Untimed laps are excluded from the result — <see cref="LmuLapResult"/> has no way to express
    /// "no time was set" — but they still hold their window, which is why this walks all the laps
    /// and filters at the end. Note that LMU <em>invalidates</em> a lap's time when it enforces
    /// track limits on it, so a cut lap usually arrives already untimed and drops out here rather
    /// than surviving as a dirty one.
    /// </para>
    /// <para>
    /// Violations can fall outside every window: the stream keeps recording after the flag, and
    /// a player who wads it into a wall on the cooldown lap produces incidents past the last
    /// lap's end. They still count toward <see cref="LmuSessionResult.IncidentCount"/> but there
    /// is no lap left for them to spoil — which is why this filters by window rather than
    /// assigning leftovers to the final lap.
    /// </para>
    /// <para>
    /// <c>TrackLimits</c> carries its own <c>Lap</c> attribute, and it agrees with this windowing
    /// exactly — 0-based against <c>Lap@num</c>'s 1-based. It is still not used as the source:
    /// <c>Incident</c> carries no such attribute, so the elapsed-time window has to be right
    /// anyway, and one mechanism that a test cross-checks against the game's own numbering beats
    /// two that can disagree.
    /// </para>
    /// </summary>
    private static List<LmuLapResult> BuildLaps(LmuDriver player)
    {
        var violations = player.Incidents.Select(i => i.ElapsedTime)
            // Track-limits events the game waved through are not violations for our purposes.
            .Concat(player.TrackLimits
                .Where(t => !string.Equals(t.Resolution, NoFurtherAction, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.ElapsedTime))
            .ToList();

        var laps = new List<LmuLapResult>();

        for (var index = 0; index < player.Laps.Count; index++)
        {
            var lap = player.Laps[index];
            if (lap.LapTime is not { } lapTime) continue;

            var windowStart = lap.ElapsedTime;
            // The next lap's start, or — for the last lap, which has no successor — this lap's own
            // duration. Anything past that belongs to the cooldown lap, not to this one.
            var windowEnd = index + 1 < player.Laps.Count
                ? player.Laps[index + 1].ElapsedTime
                : windowStart + lapTime.TotalSeconds;

            laps.Add(new LmuLapResult(lapTime, !violations.Any(et => et >= windowStart && et < windowEnd)));
        }

        return laps;
    }
}
