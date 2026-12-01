using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.RealFacts;

/// <summary>
/// Turns an XML observation plus an explicitly configured layout into ordered C/X records. Every
/// unresolved issue blocks record production; incomplete windows keep their x but never invent a
/// corner or an assigned lap.
/// </summary>
internal static class RealSessionFactsNormalizer
{
    private const double MaximumContactGapSeconds = 0.5;
    private const double MaximumContactDurationSeconds = 1.0;

    internal static RealSessionFacts Normalize(RealSessionObservation observation, TrackLayoutFacts? layout,
        bool mergeContinuousContacts = true)
    {
        ArgumentNullException.ThrowIfNull(observation);

        var issues = observation.Issues.ToList();
        var layoutMatch = MatchLayout(observation.TrackData, layout, issues);
        if (layoutMatch.IsMatch && layout is not null
            && (long)observation.Laps.Length * layout.TurnCount > int.MaxValue)
        {
            Add(issues, RealFactsIssue.InvalidLayout);
            layoutMatch = layoutMatch with { IsMatch = false };
        }

        // Events are globally time-ordered; equal timestamps keep XML document order across
        // Incident/TrackLimits. Invalid timestamps stay at the end in document order.
        var events = observation.XEvents
            .OrderBy(e => e.ElapsedTime is null)
            .ThenBy(e => e.ElapsedTime ?? 0)
            .ThenBy(e => e.SourceOrdinal)
            .ToImmutableArray();
        var canWindow = CanWindow(observation);
        if (canWindow)
            events = AssignWindows(events, observation.Laps);

        // LMU writes an unknown start for an out-lap. Completed laps still earn corners,
        // even without a valid lap time. With no charged x, missing windows cannot change
        // record ordering. Charged events need either timed windows or explicit out-lap evidence.
        var untimedWithoutX = !canWindow
            && observation.Laps.Any(lap => lap.StartElapsedTime is null)
            && events.All(e => e.X == 0);
        if (!canWindow && !untimedWithoutX && observation.Laps.Any(lap => lap.StartElapsedTime is null))
            Add(issues, RealFactsIssue.InvalidLapStart);

        var records = ImmutableArray<SafetyRecord>.Empty;
        if (issues.Count == 0 && layoutMatch.IsMatch && layout is not null && (canWindow || untimedWithoutX))
            records = BuildRecords(mergeContinuousContacts ? MergeContinuousContacts(events) : events,
                observation.Laps, layout.TurnCount);

        return new RealSessionFacts(
            observation.ReaderVersion,
            observation.EvidenceSha256,
            observation.EvidenceLength,
            observation.Kind,
            observation.SessionTag,
            observation.PlayerName,
            observation.TrackVenue,
            observation.TrackEvent,
            observation.TrackData,
            observation.LapsCompletedField,
            observation.Laps.Length,
            observation.Laps,
            events,
            layout,
            layoutMatch,
            records,
            issues.ToImmutableArray(),
            FactSource.VerifiedLmu);
    }

    private static RealLayoutMatch MatchLayout(
        string? observedTrackData, TrackLayoutFacts? layout, List<RealFactsIssue> issues)
    {
        if (layout is null)
        {
            Add(issues, RealFactsIssue.MissingLayout);
            return new(false, null, observedTrackData);
        }
        if (!IsValid(layout))
        {
            Add(issues, RealFactsIssue.InvalidLayout);
            return new(false, layout.RequiredTrackData, observedTrackData);
        }
        if (string.IsNullOrWhiteSpace(observedTrackData))
        {
            Add(issues, RealFactsIssue.MissingTrackData);
            return new(false, layout.RequiredTrackData, observedTrackData);
        }
        if (!string.Equals(observedTrackData.Trim(), layout.RequiredTrackData.Trim(), StringComparison.Ordinal))
        {
            Add(issues, RealFactsIssue.LayoutMismatch);
            return new(false, layout.RequiredTrackData, observedTrackData);
        }
        return new(true, layout.RequiredTrackData, observedTrackData);
    }

    private static bool IsValid(TrackLayoutFacts layout) =>
        !string.IsNullOrWhiteSpace(layout.LayoutKey)
        && layout.TurnCount > 0
        && !string.IsNullOrWhiteSpace(layout.Source)
        && !string.IsNullOrWhiteSpace(layout.RulesVersion)
        && !string.IsNullOrWhiteSpace(layout.RequiredTrackData);

    /// <summary>
    /// Window assignment needs a consistent lap count, contiguous 1..n numbers and reliable,
    /// strictly increasing start times. A leading unknown out-lap start is allowed only when
    /// early charged events explicitly identify that lap. Tail events need no partial-lap start.
    /// </summary>
    private static bool CanWindow(RealSessionObservation observation)
    {
        if (string.IsNullOrEmpty(observation.PlayerName))
            return false;
        if (observation.Laps.IsDefault || observation.LapsCompletedField is not { } reported
            || reported != observation.Laps.Length)
            return false;
        if (observation.Laps.Any(lap => lap.Number is null))
            return false;

        var numbers = observation.Laps.Select(lap => lap.Number!.Value).ToArray();
        if (!numbers.SequenceEqual(Enumerable.Range(1, numbers.Length)))
            return false;

        var unknownOutLap = !observation.Laps.IsEmpty && observation.Laps[0].StartElapsedTime is null;
        if (unknownOutLap && observation.Laps.Length < 2)
            return false;
        if (observation.Laps.Skip(unknownOutLap ? 1 : 0).Any(lap => lap.StartElapsedTime is null))
            return false;

        // This sentinel is only for ordering, never a replacement for the observed null start.
        var starts = observation.Laps.Select(lap => lap.StartElapsedTime ?? double.NegativeInfinity).ToArray();
        for (var i = 1; i < starts.Length; i++)
        {
            if (starts[i] <= starts[i - 1])
                return false;
        }
        if (unknownOutLap && observation.XEvents.Any(e => e.X > 0
            && (e.ElapsedTime is null || e.ElapsedTime < starts[1]) && !IdentifiesOutLap(e)))
            return false;
        return true;
    }

    // LMU TrackLimits.Lap is zero-based; RealLapFacts.Number is one-based. The next known
    // start supplies the upper bound, while Lap=0 distinguishes an out-lap cut from pre-lap X.
    private static bool IdentifiesOutLap(RealXEvent xEvent) =>
        xEvent.ElementName == "TrackLimits"
        && xEvent.Attributes.Any(a => a.Name == "Lap" && a.Value == "0");

    private static ImmutableArray<RealXEvent> AssignWindows(
        ImmutableArray<RealXEvent> events, ImmutableArray<RealLapFacts> laps)
    {
        if (laps.IsDefaultOrEmpty)
        {
            return events.Select(e => e with
            {
                Disposition = e.ElapsedTime is null
                    ? RealXDisposition.Unresolved
                    : RealXDisposition.TailAfterLastLap,
                AssignedLapNumber = null
            }).ToImmutableArray();
        }

        var starts = laps.Select(lap => lap.StartElapsedTime ?? double.NegativeInfinity).ToArray();
        var numbers = laps.Select(lap => lap.Number!.Value).ToArray();
        var result = ImmutableArray.CreateBuilder<RealXEvent>(events.Length);
        foreach (var xEvent in events)
        {
            if (xEvent.ElapsedTime is not { } elapsed)
            {
                result.Add(xEvent with { Disposition = RealXDisposition.Unresolved, AssignedLapNumber = null });
                continue;
            }

            var index = LastStartAtOrBefore(starts, elapsed);
            if (index < 0)
            {
                result.Add(xEvent with
                {
                    Disposition = RealXDisposition.BeforeFirstLap,
                    AssignedLapNumber = null
                });
            }
            else if (index == starts.Length - 1)
            {
                // The last completed lap has no next start: later events may belong to a partial
                // or in-lap, so they are a tail x sequence without an invented assigned lap.
                result.Add(xEvent with
                {
                    Disposition = RealXDisposition.TailAfterLastLap,
                    AssignedLapNumber = null
                });
            }
            else if (index == 0 && laps[0].StartElapsedTime is null && !IdentifiesOutLap(xEvent))
            {
                // Only zero-charge events can get here without explicit lap evidence.
                result.Add(xEvent with { Disposition = RealXDisposition.Unresolved, AssignedLapNumber = null });
            }
            else
            {
                result.Add(xEvent with
                {
                    Disposition = RealXDisposition.AssignedLap,
                    AssignedLapNumber = numbers[index]
                });
            }
        }
        return result.ToImmutable();
    }

    private static int LastStartAtOrBefore(double[] starts, double elapsed)
    {
        var index = Array.BinarySearch(starts, elapsed);
        return index >= 0 ? index : ~index - 1;
    }

    // The scoring sequence keeps the first report of each cluster in its original lap.
    // All reports remain in XEvents as evidence, including contacts without an exact vehicle.
    private static ImmutableArray<RealXEvent> MergeContinuousContacts(ImmutableArray<RealXEvent> events)
    {
        var scoring = ImmutableArray.CreateBuilder<RealXEvent>();
        var clusters = new Dictionary<string, (double First, double Last)>(StringComparer.Ordinal);
        foreach (var report in events)
        {
            if (report.Kind == RealXKind.Contact && report.ContactVehicle is { } vehicle
                && report.ElapsedTime is { } time)
            {
                if (clusters.TryGetValue(vehicle, out var cluster)
                    && time <= cluster.Last + MaximumContactGapSeconds
                    && time <= cluster.First + MaximumContactDurationSeconds)
                {
                    clusters[vehicle] = (cluster.First, time);
                    continue;
                }
                clusters[vehicle] = (time, time);
            }
            scoring.Add(report);
        }
        return scoring.ToImmutable();
    }

    /// <summary>
    /// Emits, per completed lap, its corners first and then that lap's x; preamble events precede
    /// the first corner block and tail events follow the last lap's corners without adding one.
    /// </summary>
    private static ImmutableArray<SafetyRecord> BuildRecords(
        ImmutableArray<RealXEvent> events, ImmutableArray<RealLapFacts> laps, int turnCount)
    {
        var records = ImmutableArray.CreateBuilder<SafetyRecord>();
        var lastIndex = laps.Length - 1;

        foreach (var xEvent in events.Where(e => e.Disposition == RealXDisposition.BeforeFirstLap))
            AppendX(records, xEvent);

        for (var i = 0; i < laps.Length; i++)
        {
            for (var corner = 0; corner < turnCount; corner++)
                records.Add(new SafetyRecord(SafetyRecordKind.Corner));

            if (i == lastIndex)
                continue;

            var lapNumber = laps[i].Number!.Value;
            foreach (var xEvent in events.Where(e =>
                         e.Disposition == RealXDisposition.AssignedLap
                         && e.AssignedLapNumber == lapNumber))
                AppendX(records, xEvent);
        }

        foreach (var xEvent in events.Where(e => e.Disposition == RealXDisposition.TailAfterLastLap))
            AppendX(records, xEvent);

        return records.ToImmutable();
    }

    private static void AppendX(ImmutableArray<SafetyRecord>.Builder records, RealXEvent xEvent)
    {
        if (xEvent.X is not { } x || x <= 0)
            return;
        for (var i = 0; i < x; i++)
            records.Add(new SafetyRecord(SafetyRecordKind.X));
    }

    private static void Add(List<RealFactsIssue> issues, RealFactsIssue issue)
    {
        if (!issues.Contains(issue))
            issues.Add(issue);
    }
}
