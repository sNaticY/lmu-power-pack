using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;

namespace LMUPowerPack.Settlement.ResumeEvidence;

/// <summary>
/// Pure in-memory merge of a caller-selected, already-attributed linear resume branch.
/// It never detects files, verifies ownership, writes a store, or decides session finality.
/// </summary>
internal static class ResumeEvidenceMerger
{
    internal static ResumeEvidenceMergeResult Merge(
        ResumeEvidenceIdentity identity,
        IReadOnlyList<ResumeEvidenceSegment> segments,
        bool mergeContinuousContacts = true)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(segments);

        var issues = new List<ResumeEvidenceIssue>();
        var p1Issues = new List<RealFactsIssue>();
        if (segments.Count == 0)
        {
            Add(issues, ResumeEvidenceIssue.EmptyEvidence);
            return Empty(p1Issues, issues);
        }

        ValidateIdentity(identity, issues);

        var merged = new List<AdoptedEvent>();
        var unique = new List<UniquelyProcessedSegment>();
        var references = new List<ResumeEvidenceReference>();
        var checkpoints = new List<ResumeEvidenceCheckpoint>();
        var seen = new Dictionary<string, SeenEvidence>(StringComparer.OrdinalIgnoreCase);
        double? previousCheckpoint = null;

        foreach (var segment in segments)
        {
            if (segment?.Observation is null)
            {
                Add(issues, ResumeEvidenceIssue.EmptyEvidence);
                continue;
            }

            var observation = segment.Observation;
            foreach (var issue in observation.Issues)
                Add(p1Issues, issue);

            ValidateObservation(identity, observation, issues);
            if (observation.EvidenceLength < 0 || string.IsNullOrWhiteSpace(observation.EvidenceSha256))
                Add(issues, ResumeEvidenceIssue.EvidenceConflict);

            var fingerprint = ObservationFingerprint(observation);
            var incoming = segment.FromPreviousCheckpoint;
            if (seen.TryGetValue(observation.EvidenceSha256, out var prior))
            {
                if (prior.Length != observation.EvidenceLength
                    || !string.Equals(prior.Fingerprint, fingerprint, StringComparison.Ordinal)
                    || !Equals(prior.Incoming, incoming))
                {
                    Add(issues, ResumeEvidenceIssue.EvidenceConflict);
                }

                // Exact replay is idempotent: no new event, checkpoint or reference.
                continue;
            }

            seen[observation.EvidenceSha256] = new SeenEvidence(
                observation.EvidenceLength, fingerprint, incoming);
            var uniqueIndex = unique.Count;
            unique.Add(new UniquelyProcessedSegment(observation, incoming));
            references.Add(new ResumeEvidenceReference(
                observation.EvidenceSha256, observation.EvidenceLength, uniqueIndex, IsTerminal: false));

            if (uniqueIndex == 0)
            {
                if (incoming is not null)
                    Add(issues, ResumeEvidenceIssue.UnexpectedCheckpoint);
                AddBaseEvents(merged, observation, issues);
            }
            else if (incoming is null)
            {
                Add(issues, ResumeEvidenceIssue.MissingCheckpoint);
            }
            else if (!IsValidCheckpoint(incoming, issues))
            {
                // Invalid checkpoint: do not merge this segment; preserve its terminal facts only.
            }
            else if (previousCheckpoint is { } previous && incoming.SessionElapsedTime <= previous)
            {
                Add(issues, ResumeEvidenceIssue.BranchConflict);
            }
            else
            {
                previousCheckpoint = incoming.SessionElapsedTime;
                var parent = unique[^2].Observation;
                checkpoints.Add(new ResumeEvidenceCheckpoint(
                    incoming.SaveHash,
                    incoming.SessionElapsedTime,
                    parent.EvidenceSha256,
                    observation.EvidenceSha256));
                RemoveParentSuffix(merged, parent.EvidenceSha256, incoming.SessionElapsedTime);
                MergeChildEvents(merged, observation, incoming.SessionElapsedTime, issues);
            }

        }

        var terminal = unique.Count == 0 ? null : unique[^1].Observation;
        if (terminal is not null && unique.Count > 1)
            ValidateTerminal(unique, issues);

        var evidenceReferences = references
            .Select((reference, index) => reference with { IsTerminal = index == references.Count - 1 })
            .ToImmutableArray();
        var terminalReference = evidenceReferences.LastOrDefault();

        var p1 = p1Issues.Distinct().ToImmutableArray();
        var issueArray = issues.Distinct().ToImmutableArray();
        var digest = terminal is null ? null : BuildDigest(identity, evidenceReferences, checkpoints, merged, terminal);

        var records = ImmutableArray<SafetyRecord>.Empty;
        if (terminal is not null && digest is not null && issueArray.IsEmpty && p1.IsEmpty)
        {
            var derived = BuildDerivedObservation(identity, terminal, merged, digest);
            var facts = RealSessionFactsNormalizer.Normalize(derived, identity.Layout, mergeContinuousContacts);
            if (!facts.Issues.IsEmpty)
                p1 = p1.AddRange(facts.Issues.Distinct());
            else if (facts.IsReady)
                records = facts.SafetyRecords;
        }

        return new ResumeEvidenceMergeResult(
            digest,
            evidenceReferences,
            terminalReference,
            checkpoints.ToImmutableArray(),
            terminal?.Laps ?? ImmutableArray<RealLapFacts>.Empty,
            terminal?.LapsCompletedField,
            merged.Select(item => new ResumeMergedXEvent(
                item.Event,
                item.Sources[0].EvidenceSha256,
                item.Sources[0].EvidenceLength,
                item.Sources[0].OriginalSourceOrdinal,
                item.Sources.ToImmutableArray())).ToImmutableArray(),
            records,
            p1,
            issueArray);
    }

    private static void ValidateIdentity(ResumeEvidenceIdentity identity, List<ResumeEvidenceIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(identity.AttemptId)
            || string.IsNullOrWhiteSpace(identity.SessionId)
            || string.IsNullOrWhiteSpace(identity.PlayerName)
            || string.IsNullOrWhiteSpace(identity.VehicleId)
            || string.IsNullOrWhiteSpace(identity.TrackData)
            || identity.Layout is null
            || string.IsNullOrWhiteSpace(identity.Layout.LayoutKey)
            || string.IsNullOrWhiteSpace(identity.Layout.Source)
            || string.IsNullOrWhiteSpace(identity.Layout.RulesVersion)
            || string.IsNullOrWhiteSpace(identity.Layout.RequiredTrackData)
            || identity.Layout.TurnCount <= 0)
        {
            Add(issues, ResumeEvidenceIssue.InvalidIdentity);
        }

        if (identity.Layout is not null
            && !string.IsNullOrWhiteSpace(identity.TrackData)
            && !string.IsNullOrWhiteSpace(identity.Layout.RequiredTrackData)
            && !string.Equals(identity.Layout.RequiredTrackData.Trim(), identity.TrackData.Trim(), StringComparison.Ordinal))
            Add(issues, ResumeEvidenceIssue.InvalidIdentity);
    }

    private static void ValidateObservation(
        ResumeEvidenceIdentity identity,
        RealSessionObservation observation,
        List<ResumeEvidenceIssue> issues)
    {
        if (!string.Equals(observation.ReaderVersion, RealFactsVersions.ReaderVersion, StringComparison.Ordinal))
            Add(issues, ResumeEvidenceIssue.UnsupportedReaderVersion);
        if (observation.Kind != identity.Kind
            || !string.Equals(observation.PlayerName, identity.PlayerName, StringComparison.Ordinal)
            || !string.Equals(observation.TrackData, identity.TrackData, StringComparison.Ordinal))
            Add(issues, ResumeEvidenceIssue.IdentityMismatch);
    }

    private static bool IsValidCheckpoint(
        ResumeCheckpointReference checkpoint, List<ResumeEvidenceIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(checkpoint.SaveHash))
        {
            Add(issues, ResumeEvidenceIssue.EvidenceConflict);
            return false;
        }

        if (!double.IsFinite(checkpoint.SessionElapsedTime) || checkpoint.SessionElapsedTime < 0)
        {
            Add(issues, ResumeEvidenceIssue.InvalidCheckpointTime);
            return false;
        }

        return true;
    }

    private static void AddBaseEvents(
        List<AdoptedEvent> merged, RealSessionObservation observation, List<ResumeEvidenceIssue> issues)
    {
        foreach (var xEvent in observation.XEvents)
        {
            if (xEvent.ElapsedTime is null)
                Add(issues, ResumeEvidenceIssue.UnresolvedEventTime);
            merged.Add(new AdoptedEvent(
                xEvent,
                new ResumeEventSource(
                    observation.EvidenceSha256,
                    observation.EvidenceLength,
                    xEvent.SourceOrdinal)));
        }
    }

    private static void RemoveParentSuffix(
        List<AdoptedEvent> merged, string parentHash, double checkpointElapsed)
    {
        merged.RemoveAll(item =>
            item.Sources.Any(source => string.Equals(source.EvidenceSha256, parentHash, StringComparison.OrdinalIgnoreCase))
            && item.Event.ElapsedTime is { } elapsed
            && elapsed >= checkpointElapsed);
    }

    private static void MergeChildEvents(
        List<AdoptedEvent> merged,
        RealSessionObservation child,
        double checkpointElapsed,
        List<ResumeEvidenceIssue> issues)
    {
        var existingByKey = IndicesByKey(merged);
        var fileCounts = new Dictionary<EventKey, int>();

        foreach (var xEvent in child.XEvents)
        {
            if (xEvent.ElapsedTime is null)
            {
                Add(issues, ResumeEvidenceIssue.UnresolvedEventTime);
                continue;
            }

            var key = EventKey.From(xEvent);
            fileCounts.TryGetValue(key, out var seenInFile);
            var occurrence = seenInFile + 1;
            fileCounts[key] = occurrence;
            var source = new ResumeEventSource(
                child.EvidenceSha256, child.EvidenceLength, xEvent.SourceOrdinal);

            if (xEvent.ElapsedTime < checkpointElapsed)
            {
                if (existingByKey.TryGetValue(key, out var prefixIndices)
                    && occurrence <= prefixIndices.Count)
                    AddSource(merged[prefixIndices[occurrence - 1]], source);
                else
                    Add(issues, ResumeEvidenceIssue.InheritedEventMismatch);
                continue;
            }

            if (existingByKey.TryGetValue(key, out var existingIndices)
                && occurrence <= existingIndices.Count)
            {
                // Same record observed in another file: attach provenance, do not add x again.
                AddSource(merged[existingIndices[occurrence - 1]], source);
                continue;
            }

            var newIndex = merged.Count;
            merged.Add(new AdoptedEvent(xEvent, source));
            if (!existingByKey.TryGetValue(key, out var indices))
            {
                indices = new List<int>();
                existingByKey[key] = indices;
            }
            if (occurrence > indices.Count + 1)
                Add(issues, ResumeEvidenceIssue.EvidenceConflict);
            indices.Add(newIndex);
        }
    }

    private static Dictionary<EventKey, List<int>> IndicesByKey(IEnumerable<AdoptedEvent> events)
    {
        var indices = new Dictionary<EventKey, List<int>>();
        var index = 0;
        foreach (var item in events)
        {
            if (item.Event.ElapsedTime is not null)
            {
                var key = EventKey.From(item.Event);
                if (!indices.TryGetValue(key, out var list))
                {
                    list = new List<int>();
                    indices[key] = list;
                }
                list.Add(index);
            }
            index++;
        }
        return indices;
    }

    private static void AddSource(AdoptedEvent retained, ResumeEventSource source)
    {
        if (!retained.Sources.Any(existing =>
                existing.EvidenceLength == source.EvidenceLength
                && existing.OriginalSourceOrdinal == source.OriginalSourceOrdinal
                && string.Equals(existing.EvidenceSha256, source.EvidenceSha256, StringComparison.OrdinalIgnoreCase)))
            retained.Sources.Add(source);
    }

    private static void ValidateTerminal(
        List<UniquelyProcessedSegment> unique, List<ResumeEvidenceIssue> issues)
    {
        // Validate every selected parent -> child edge. A later increase must not hide an
        // intermediate rollback (for example 5 -> 4 -> 6).
        for (var index = 1; index < unique.Count; index++)
        {
            var parent = unique[index - 1].Observation;
            var child = unique[index].Observation;
            if (child.LapsCompletedField is { } childCount
                && parent.LapsCompletedField is { } parentCount
                && childCount < parentCount)
            {
                Add(issues, ResumeEvidenceIssue.BranchConflict);
            }

            var checkpoint = unique[index].IncomingCheckpoint;
            if (checkpoint is null
                || string.IsNullOrWhiteSpace(checkpoint.SaveHash)
                || !double.IsFinite(checkpoint.SessionElapsedTime)
                || checkpoint.SessionElapsedTime < 0)
                continue;

            // Only the retained prefix is fixed. A parent lap whose start is before the
            // checkpoint anchors retained events (including the final lap crossing the
            // checkpoint); its number and exact start must survive in the child. Lap times and
            // other optional fields are deliberately not compared.
            foreach (var parentLap in RetainedPrefix(parent, checkpoint.SessionElapsedTime))
            {
                if (parentLap.Number is not { } number || parentLap.StartElapsedTime is not { } start)
                    continue;
                var childLap = child.Laps.FirstOrDefault(lap => lap.Number == number);
                if (childLap?.StartElapsedTime is not { } childStart
                    || childStart != start)
                    Add(issues, ResumeEvidenceIssue.BranchConflict);
            }

            // A common lap may not be moved into the retained prefix by only the child. If either
            // side starts before the checkpoint, both known starts must be exactly equal. Common
            // laps that start at/after the checkpoint may change; child-only laps are not rejected.
            foreach (var childLap in child.Laps)
            {
                if (childLap.Number is not { } number)
                    continue;
                var parentLap = parent.Laps.FirstOrDefault(lap => lap.Number == number);
                if (parentLap is null)
                    continue;

                var parentInPrefix = parentLap.StartElapsedTime is { } parentStart
                    && parentStart < checkpoint.SessionElapsedTime;
                var childInPrefix = childLap.StartElapsedTime is { } childStart
                    && childStart < checkpoint.SessionElapsedTime;
                if (!parentInPrefix && !childInPrefix)
                    continue;

                if (parentLap.StartElapsedTime is not { } parentPrefixStart
                    || childLap.StartElapsedTime is not { } childPrefixStart
                    || parentPrefixStart != childPrefixStart)
                    Add(issues, ResumeEvidenceIssue.BranchConflict);
            }
        }
    }

    /// <summary>
    /// Retained parent laps: every lap starting before the checkpoint, including the final lap
    /// whose next start is after the checkpoint (or unknown). If a next start is known and
    /// &lt;= checkpoint, the lap is closed and iteration continues. This never infers completion
    /// from a missing lap time.
    /// </summary>
    private static IEnumerable<RealLapFacts> RetainedPrefix(
        RealSessionObservation parent, double checkpointElapsed)
    {
        for (var index = 0; index < parent.Laps.Length; index++)
        {
            var lap = parent.Laps[index];
            if (lap.StartElapsedTime is not { } start || start >= checkpointElapsed)
                yield break;

            yield return lap;

            if (index + 1 >= parent.Laps.Length)
                yield break;

            var nextStart = parent.Laps[index + 1].StartElapsedTime;
            if (nextStart is null || nextStart > checkpointElapsed)
                yield break;
        }
    }

    private static RealSessionObservation BuildDerivedObservation(
        ResumeEvidenceIdentity identity,
        RealSessionObservation terminal,
        List<AdoptedEvent> merged,
        string digest)
    {
        var events = merged
            .Select((item, index) => item.Event with { SourceOrdinal = index })
            .ToImmutableArray();
        return new RealSessionObservation(
            RealFactsVersions.ReaderVersion,
            "derived:" + digest,
            0,
            identity.Kind,
            terminal.SessionTag,
            identity.PlayerName,
            terminal.TrackVenue,
            terminal.TrackEvent,
            identity.TrackData,
            terminal.LapsCompletedField,
            terminal.Laps,
            events,
            ImmutableArray<RealFactsIssue>.Empty,
            terminal.DriverNames);
    }

    private static string BuildDigest(
        ResumeEvidenceIdentity identity,
        ImmutableArray<ResumeEvidenceReference> references,
        List<ResumeEvidenceCheckpoint> checkpoints,
        List<AdoptedEvent> merged,
        RealSessionObservation terminal)
    {
        var text = new StringBuilder();
        Append(text, identity.AttemptId);
        Append(text, identity.SessionId);
        Append(text, identity.Kind.ToString());
        Append(text, identity.PlayerName);
        Append(text, identity.VehicleId);
        Append(text, identity.TrackData);
        Append(text, identity.Layout?.LayoutKey ?? "");
        Append(text, identity.Layout?.Source ?? "");
        Append(text, identity.Layout?.RulesVersion ?? "");
        Append(text, identity.Layout?.RequiredTrackData ?? "");
        Append(text, identity.Layout?.TurnCount.ToString(CultureInfo.InvariantCulture) ?? "");

        foreach (var reference in references)
        {
            Append(text, reference.Sha256);
            Append(text, reference.Length.ToString(CultureInfo.InvariantCulture));
            Append(text, reference.Sequence.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var checkpoint in checkpoints)
        {
            Append(text, checkpoint.SaveHash);
            Append(text, checkpoint.SessionElapsedTime.ToString("R", CultureInfo.InvariantCulture));
            Append(text, checkpoint.ParentEvidenceSha256);
            Append(text, checkpoint.ChildEvidenceSha256);
        }

        foreach (var item in merged)
        {
            foreach (var source in item.Sources)
            {
                Append(text, source.EvidenceSha256);
                Append(text, source.EvidenceLength.ToString(CultureInfo.InvariantCulture));
                Append(text, source.OriginalSourceOrdinal.ToString(CultureInfo.InvariantCulture));
            }
            AppendEvent(text, item.Event);
        }

        Append(text, terminal.LapsCompletedField?.ToString(CultureInfo.InvariantCulture) ?? "null");
        foreach (var lap in terminal.Laps)
        {
            Append(text, lap.Number?.ToString(CultureInfo.InvariantCulture) ?? "null");
            Append(text, lap.StartElapsedTime?.ToString("R", CultureInfo.InvariantCulture) ?? "null");
            Append(text, lap.RawElapsedTime ?? "null");
            Append(text, lap.LapTime?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "null");
            Append(text, lap.RawLapTime ?? "null");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void AppendEvent(StringBuilder text, RealXEvent xEvent)
    {
        Append(text, xEvent.Kind.ToString());
        Append(text, xEvent.X?.ToString(CultureInfo.InvariantCulture) ?? "null");
        Append(text, xEvent.ElapsedTime?.ToString("R", CultureInfo.InvariantCulture) ?? "null");
        Append(text, xEvent.RawElapsedTime ?? "null");
        Append(text, xEvent.ElementName);
        Append(text, xEvent.RawText);
        Append(text, xEvent.AttributedDriver ?? "null");
        Append(text, xEvent.AssignedLapNumber?.ToString(CultureInfo.InvariantCulture) ?? "null");
        Append(text, xEvent.Disposition.ToString());
        foreach (var attribute in xEvent.Attributes.OrderBy(a => a.Name, StringComparer.Ordinal)
                     .ThenBy(a => a.Value, StringComparer.Ordinal))
        {
            Append(text, attribute.Name);
            Append(text, attribute.Value);
        }
    }

    private static void Append(StringBuilder text, string? value)
    {
        if (value is null)
        {
            text.Append("-1:\n");
            return;
        }
        text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');
    }

    private static string ObservationFingerprint(RealSessionObservation observation) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(observation)));

    private static void Add(List<ResumeEvidenceIssue> issues, ResumeEvidenceIssue issue)
    {
        if (!issues.Contains(issue))
            issues.Add(issue);
    }

    private static void Add(List<RealFactsIssue> issues, RealFactsIssue issue)
    {
        if (!issues.Contains(issue))
            issues.Add(issue);
    }

    private static ResumeEvidenceMergeResult Empty(
        List<RealFactsIssue> p1Issues, List<ResumeEvidenceIssue> issues) =>
        new(null, ImmutableArray<ResumeEvidenceReference>.Empty, null,
            ImmutableArray<ResumeEvidenceCheckpoint>.Empty, ImmutableArray<RealLapFacts>.Empty,
            null, ImmutableArray<ResumeMergedXEvent>.Empty, ImmutableArray<SafetyRecord>.Empty,
            p1Issues.Distinct().ToImmutableArray(), issues.Distinct().ToImmutableArray());

    private sealed record UniquelyProcessedSegment(
        RealSessionObservation Observation,
        ResumeCheckpointReference? IncomingCheckpoint);

    private sealed class AdoptedEvent
    {
        internal AdoptedEvent(RealXEvent xEvent, ResumeEventSource source)
        {
            Event = xEvent;
            Sources = [source];
        }

        internal RealXEvent Event { get; }
        internal List<ResumeEventSource> Sources { get; }
    }

    private sealed record SeenEvidence(
        long Length, string Fingerprint, ResumeCheckpointReference? Incoming);

    private readonly record struct EventKey(
        RealXKind Kind,
        string? AttributedDriver,
        double? ElapsedTime,
        string ElementName,
        string RawText,
        string CanonicalAttributes)
    {
        internal static EventKey From(RealXEvent xEvent) => new(
            xEvent.Kind,
            xEvent.AttributedDriver,
            xEvent.ElapsedTime,
            xEvent.ElementName,
            xEvent.RawText,
            CanonicalAttributesOf(xEvent.Attributes));

        private static string CanonicalAttributesOf(ImmutableArray<RealXmlAttribute> attributes) =>
            string.Join("\u001f", attributes
                .OrderBy(attribute => attribute.Name, StringComparer.Ordinal)
                .ThenBy(attribute => attribute.Value, StringComparer.Ordinal)
                .Select(attribute =>
                    $"{attribute.Name.Length}:{attribute.Name}{attribute.Value.Length}:{attribute.Value}"));
    }
}
