using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.SaveRefresh;

/// <summary>
/// Pure fallback matcher. It never guesses a race from currentSession/venue/display names and
/// uses the persisted uniqueSessionID to constrain weekend lineage, not as player identity.
/// </summary>
internal static class LmuSaveMatcher
{
    // Native SaveLoad snapshots: Practice=1, Qualify=5 (Monza placement 2026-10-31), Race=10.
    internal static SessionKind? KindForNativeStage(int? stage) => stage switch
    {
        1 => SessionKind.Practice,
        5 => SessionKind.Qualifying,
        10 => SessionKind.Race,
        _ => null
    };
    internal static LmuSaveMatchResult Match(LmuSaveMatchInput? input)
    {
        var assessments = ImmutableArray.CreateBuilder<LmuSaveCandidateAssessment>();
        var issues = new List<LmuSaveIssue>();

        if (input is null)
            return Incomplete(null, null, assessments, issues, "match input is required", "MissingMatchInput");

        var snapshot = input.Snapshot;
        var baseline = input.Baseline;
        var attemptStart = input.AttemptStartedAtUtc.ToUniversalTime();

        if (string.IsNullOrWhiteSpace(input.AttemptId)
            || string.IsNullOrWhiteSpace(input.SessionId)
            || string.IsNullOrWhiteSpace(input.FrozenConfigDigest))
        {
            Add(issues, LmuSaveIssueKind.MissingMatchInput, "identity", "attempt/session/config digest is required");
            return Incomplete(input, snapshot, assessments, issues,
                "incomplete match identity", "MissingMatchInput");
        }
        if (input.Kind is not (SessionKind.Race or SessionKind.Qualifying or SessionKind.Practice))
        {
            Add(issues, LmuSaveIssueKind.MissingMatchInput, "kind", $"unknown session kind {input.Kind}");
            return Incomplete(input, snapshot, assessments, issues, "unknown session kind", "MissingMatchInput");
        }
        if (attemptStart == default)
        {
            Add(issues, LmuSaveIssueKind.MissingMatchInput, "attemptStart", "attempt start is required");
            return Incomplete(input, snapshot, assessments, issues, "missing attempt start", "MissingMatchInput");
        }
        if (string.IsNullOrWhiteSpace(input.ExpectedScene)
            || string.IsNullOrWhiteSpace(input.ExpectedPlayerVehicleDisplay)
            || string.IsNullOrWhiteSpace(input.MappingProfileVersion)
            || !double.IsFinite(input.ExpectedDurationMinutes)
            || input.ExpectedDurationMinutes <= 0)
        {
            Add(issues, LmuSaveIssueKind.MissingMapping, "mapping",
                "explicit scene, player vehicle display, duration and profile version are required");
            return Incomplete(input, snapshot, assessments, issues,
                "explicit mapping is incomplete", "MissingMapping");
        }
        if (snapshot is null)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, "snapshot", "snapshot is required");
            return Incomplete(input, null, assessments, issues, "snapshot is missing", "IncompleteSnapshot");
        }
        if (snapshot.Status == LmuSaveScanStatus.Corrupt)
        {
            Add(issues, LmuSaveIssueKind.CorruptSnapshot, snapshot.RootPath, "snapshot is corrupt");
            return Corrupt(input, snapshot, assessments, issues, "snapshot is corrupt", "CorruptSnapshot");
        }
        if (snapshot.Status == LmuSaveScanStatus.Incomplete)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "snapshot is incomplete");
            return Incomplete(input, snapshot, assessments, issues, "snapshot is incomplete", "IncompleteSnapshot");
        }
        if (!snapshot.IsComplete)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "snapshot is not complete");
            return Incomplete(input, snapshot, assessments, issues, "snapshot is not complete", "IncompleteSnapshot");
        }
        if (snapshot.ScannedAtUtc == default)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "missing scan start timestamp");
            return Incomplete(input, snapshot, assessments, issues, "snapshot timestamp is missing", "IncompleteSnapshot");
        }
        if (snapshot.CompletedAtUtc == default)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "missing scan completion timestamp");
            return Incomplete(input, snapshot, assessments, issues, "snapshot completion timestamp is missing", "IncompleteSnapshot");
        }
        var scanStart = snapshot.ScannedAtUtc.ToUniversalTime();
        var scanEnd = snapshot.CompletedAtUtc.ToUniversalTime();
        if (scanEnd < scanStart)
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "scan window is inverted");
            return Incomplete(input, snapshot, assessments, issues, "snapshot window is invalid", "IncompleteSnapshot");
        }
        if (string.IsNullOrWhiteSpace(snapshot.SetDigest))
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "missing set digest");
            return Incomplete(input, snapshot, assessments, issues, "snapshot digest is missing", "IncompleteSnapshot");
        }
        if (snapshot.Entries
            .GroupBy(entry => (entry.Category, entry.Name), new CategoryNameComparer())
            .Any(group => group.Count() > 1))
        {
            Add(issues, LmuSaveIssueKind.IncompleteSnapshot, snapshot.RootPath, "duplicate entries");
            return Incomplete(input, snapshot, assessments, issues, "snapshot has duplicate entries", "IncompleteSnapshot");
        }

        if (baseline is null)
        {
            Add(issues, LmuSaveIssueKind.MissingBaseline, "baseline", "baseline is required");
            return Incomplete(input, snapshot, assessments, issues, "pre-run baseline is missing", "MissingBaseline");
        }
        if (!baseline.IsComplete)
        {
            Add(issues, LmuSaveIssueKind.IncompleteBaseline, baseline.RootPath, "baseline is not complete");
            return Incomplete(input, snapshot, assessments, issues, "baseline is incomplete", "IncompleteBaseline");
        }
        if (baseline.CapturedAtUtc.ToUniversalTime() > attemptStart)
        {
            Add(issues, LmuSaveIssueKind.BaselineAfterAttemptStart, baseline.RootPath,
                "baseline was captured after attempt start");
            return Incomplete(input, snapshot, assessments, issues,
                "baseline is after attempt start", "BaselineAfterAttemptStart");
        }
        if (!string.Equals(baseline.RootPath, snapshot.RootPath, StringComparison.OrdinalIgnoreCase))
        {
            Add(issues, LmuSaveIssueKind.IncompleteBaseline, baseline.RootPath, "baseline root differs from snapshot");
            return Incomplete(input, snapshot, assessments, issues, "baseline root differs", "IncompleteBaseline");
        }

        var baselineMap = new Dictionary<(LmuSaveCategory, string), LmuSaveBaselineEntry>(
            new CategoryNameComparer());
        var baselineContent = new HashSet<(string Sha256, long Length)>();
        foreach (var entry in baseline.Entries)
        {
            if (!baselineMap.TryAdd((entry.Category, entry.Name), entry))
            {
                Add(issues, LmuSaveIssueKind.IncompleteBaseline, baseline.RootPath, "duplicate baseline entries");
                return Incomplete(input, snapshot, assessments, issues,
                    "baseline has duplicate entries", "IncompleteBaseline");
            }
            baselineContent.Add((entry.Sha256, entry.Length));
        }

        var scanTime = scanEnd;
        var eligible = new List<LmuSaveEntry>();
        foreach (var entry in snapshot.Entries
                     .OrderBy(item => item.Category)
                     .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            var assessment = Assess(entry, baselineMap, baselineContent, scanTime, input, attemptStart);
            assessments.Add(assessment);
            if (assessment.Classification == LmuSaveCandidateClass.Eligible)
                eligible.Add(entry);
        }

        if (assessments.Any(a => a.Classification == LmuSaveCandidateClass.CorruptOrUnreadable))
        {
            Add(issues, LmuSaveIssueKind.CorruptCandidate, "snapshot", "a potentially relevant save is corrupt");
            return Corrupt(input, snapshot, assessments, issues,
                "a potentially relevant save is corrupt", "CorruptCandidate");
        }
        if (assessments.Any(a => a.Classification is
                LmuSaveCandidateClass.MissingNecessaryField
                or LmuSaveCandidateClass.ConflictingMetadata
                or LmuSaveCandidateClass.ConflictingTimestamp
                or LmuSaveCandidateClass.VehicleMismatch
                or LmuSaveCandidateClass.DurationMismatch))
        {
            Add(issues, LmuSaveIssueKind.IncompleteCandidate, "snapshot",
                "a potentially relevant save has missing/conflicting fields");
            return Incomplete(input, snapshot, assessments, issues,
                "a potentially relevant save is incomplete or conflicting", "IncompleteCandidate");
        }

        if (eligible.Count > 1 && input.Continuation is { } continuation
            && MatchContinuation(eligible, continuation) is { } preferred)
            eligible = [preferred];

        if (eligible.Count > 0 && input.Continuation is { } retained
            && eligible.All(entry => retained.EarlierCheckpointHashes.Contains(entry.Sha256)))
        {
            Add(issues, LmuSaveIssueKind.IncompleteCandidate, "snapshot", "Only older retained checkpoints are available.");
            return Incomplete(input, snapshot, assessments, issues, "Only older retained checkpoints are available.", "IncompleteCandidate");
        }

        if (eligible.Count == 1)
        {
            var matched = eligible[0];
            return new LmuSaveMatchResult(
                LmuSaveMatchOutcome.UniqueMatch,
                matched,
                assessments.ToImmutable(),
                $"unique eligible mid-session save {matched.Name}",
                LmuSaveFingerprints.Entry(matched),
                snapshot.SetDigest,
                baseline.SetDigest,
                input.MappingProfileVersion,
                input.FrozenConfigDigest,
                ImmutableArray<LmuSaveIssue>.Empty);
        }
        if (eligible.Count > 1)
        {
            Add(issues, LmuSaveIssueKind.AmbiguousCandidates, "snapshot",
                $"{eligible.Count} eligible mid-session saves");
            return new LmuSaveMatchResult(
                LmuSaveMatchOutcome.Ambiguous,
                null,
                assessments.ToImmutable(),
                $"{eligible.Count} eligible mid-session saves",
                null,
                snapshot.SetDigest,
                baseline.SetDigest,
                input.MappingProfileVersion,
                input.FrozenConfigDigest,
                issues.ToImmutableArray());
        }

        return new LmuSaveMatchResult(
            LmuSaveMatchOutcome.NoMatch,
            null,
            assessments.ToImmutable(),
            "no eligible mid-session save; all entries safely classified",
            null,
            snapshot.SetDigest,
            baseline.SetDigest,
            input.MappingProfileVersion,
            input.FrozenConfigDigest,
            ImmutableArray<LmuSaveIssue>.Empty);
    }

    private static LmuSaveEntry? MatchContinuation(List<LmuSaveEntry> eligible, LmuSaveContinuation continuation)
    {
        var candidates = eligible.Where(entry => !continuation.EarlierCheckpointHashes.Contains(entry.Sha256)).ToArray();
        if (continuation.ResumeCompletedAtUtc is { } resumedAt)
        {
            // LMU can leave the checkpoint we just loaded alongside the next save. Resolve
            // only a single new checkpoint that advances that confirmed resume.
            var newCandidates = candidates.Where(entry => entry.Sha256 != continuation.RetainedSha256).ToArray();
            if (newCandidates is [var next] && next.LastWriteTimeUtc.UtcDateTime >= resumedAt
                && next.Save?.SessionET > continuation.RetainedElapsedTime) return next;
        }

        // After SaveProgress retains the new checkpoint, rechecks use that same decision
        // until the next confirmed load. Older retained copies can still exist on disk.
        return candidates is [var retained] && retained.Sha256 == continuation.RetainedSha256 ? retained : null;
    }

    private static LmuSaveCandidateAssessment Assess(
        LmuSaveEntry entry,
        IReadOnlyDictionary<(LmuSaveCategory, string), LmuSaveBaselineEntry> baseline,
        IReadOnlySet<(string Sha256, long Length)> baselineContent,
        DateTimeOffset scanTime,
        LmuSaveMatchInput input,
        DateTimeOffset attemptStart)
    {
        if (entry.Category == LmuSaveCategory.Backup && input.ExpectedNativeSessionId is not > 0)
            return Assessment(entry, LmuSaveCandidateClass.BackupCategory,
                "backup recovery requires an exact persisted native weekend identity");

        baseline.TryGetValue((entry.Category, entry.Name), out var baselineEntry);
        if (baselineEntry is not null
            && string.Equals(baselineEntry.Sha256, entry.Sha256, StringComparison.Ordinal)
            && baselineEntry.Length == entry.Length)
        {
            return Assessment(entry, LmuSaveCandidateClass.BaselineUnchanged,
                "same bytes as baseline; mtime alone cannot make it new");
        }
        if (baselineContent.Contains((entry.Sha256, entry.Length)))
        {
            return Assessment(entry, LmuSaveCandidateClass.BaselineUnchanged,
                "same bytes as a baseline save; a new name cannot make it new");
        }

        var writeTime = entry.LastWriteTimeUtc.ToUniversalTime();
        if (writeTime < attemptStart)
            return Assessment(entry, LmuSaveCandidateClass.OutsideTimeWindow,
                "last write is before attempt start");

        if (entry.Save is null || entry.HasCorruptIssues)
            return Assessment(entry, LmuSaveCandidateClass.CorruptOrUnreadable,
                "new/changed entry cannot be read");

        var save = entry.Save;
        if (input.ExpectedNativeSessionId is { } expectedNative)
        {
            if (save.UniqueSessionId is null)
                return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField, "uniqueSessionID is missing");
            if (save.UniqueSessionId != expectedNative)
                return Assessment(entry, LmuSaveCandidateClass.NativeSessionMismatch, "save belongs to a different native weekend");
        }
        if (save.SessionFinished is null || save.SessionET is null)
            return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                "sessionFinished/sessionET is missing");
        if (!double.IsFinite(save.SessionET.Value))
            return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                "sessionET is not finite");
        var raceStart = input.ExpectedNativeSessionId is > 0 && input.Kind == SessionKind.Race
            && KindForNativeStage(save.CurrentSession) == SessionKind.Race && save.SessionET == 0;
        if (save.SessionFinished != false || (save.SessionET <= 0 && !raceStart))
            return Assessment(entry, LmuSaveCandidateClass.NotMidSession,
                "session is finished or has no resumable session time");

        if (input.ExpectedNativeSessionId is not null)
        {
            // Confirmed by the controlled load experiment. Preset durations describe the whole
            // weekend, not which stage this snapshot saves. Unknown stage codes stay blocked.
            var savedKind = KindForNativeStage(save.CurrentSession);
            if (savedKind is null)
                return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                    "currentSession has no confirmed stage mapping");
            if (savedKind != input.Kind)
                return Assessment(entry, LmuSaveCandidateClass.SessionKindMismatch,
                    "the native weekend matches but this save is for a different stage");
        }

        if (string.IsNullOrWhiteSpace(save.SceneDescription))
            return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                "scene description is missing");
        if (!string.Equals(save.SceneDescription, input.ExpectedScene, StringComparison.Ordinal))
            return Assessment(entry, LmuSaveCandidateClass.SceneMismatch,
                "scene does not match");

        if (string.IsNullOrWhiteSpace(save.PlayerVehicleDisplay))
            return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                "player vehicle display is missing");
        if (!string.Equals(save.PlayerVehicleDisplay, input.ExpectedPlayerVehicleDisplay,
                StringComparison.Ordinal))
            return Assessment(entry, LmuSaveCandidateClass.VehicleMismatch,
                "player vehicle display does not match");

        var duration = save.DurationMinutesFor(input.Kind);
        if (duration is null)
            return Assessment(entry, LmuSaveCandidateClass.MissingNecessaryField,
                "duration for session kind is missing");
        if (duration.Value != input.ExpectedDurationMinutes)
            return Assessment(entry, LmuSaveCandidateClass.DurationMismatch,
                "duration conflicts after scene/vehicle matched");

        if (!entry.Issues.IsDefaultOrEmpty
            && entry.Issues.Any(issue => issue.Kind == LmuSaveIssueKind.InvalidField))
            return Assessment(entry, LmuSaveCandidateClass.ConflictingMetadata,
                "a known field has an invalid shape");

        if (writeTime > scanTime)
            return Assessment(entry, LmuSaveCandidateClass.ConflictingTimestamp,
                "last write is after scan completion");

        if (!string.IsNullOrWhiteSpace(input.ExpectedCarAssetId)
            && !save.Grid.IsDefaultOrEmpty
            && !save.Grid.Contains(input.ExpectedCarAssetId, StringComparer.Ordinal))
            return Assessment(entry, LmuSaveCandidateClass.ConflictingMetadata,
                "Grid does not contain the expected car id");

        return Assessment(entry, LmuSaveCandidateClass.Eligible,
            "new/changed mid-session save matches scene, vehicle and duration");
    }

    private static LmuSaveCandidateAssessment Assessment(
        LmuSaveEntry entry, LmuSaveCandidateClass classification, string reason) =>
        new(entry.Name, entry.Category, classification, reason);

    private static LmuSaveMatchResult Incomplete(
        LmuSaveMatchInput? input,
        LmuSaveScanResult? snapshot,
        ImmutableArray<LmuSaveCandidateAssessment>.Builder assessments,
        List<LmuSaveIssue> issues,
        string reason,
        string code)
    {
        return new LmuSaveMatchResult(
            LmuSaveMatchOutcome.Incomplete,
            null,
            assessments.ToImmutable(),
            reason,
            null,
            snapshot?.SetDigest,
            input?.Baseline?.SetDigest,
            input?.MappingProfileVersion,
            input?.FrozenConfigDigest,
            issues.ToImmutableArray());
    }

    private static LmuSaveMatchResult Corrupt(
        LmuSaveMatchInput? input,
        LmuSaveScanResult? snapshot,
        ImmutableArray<LmuSaveCandidateAssessment>.Builder assessments,
        List<LmuSaveIssue> issues,
        string reason,
        string code)
    {
        return new LmuSaveMatchResult(
            LmuSaveMatchOutcome.Corrupt,
            null,
            assessments.ToImmutable(),
            reason,
            null,
            snapshot?.SetDigest,
            input?.Baseline?.SetDigest,
            input?.MappingProfileVersion,
            input?.FrozenConfigDigest,
            issues.ToImmutableArray());
    }

    private static void Add(List<LmuSaveIssue> issues, LmuSaveIssueKind kind, string path, string detail) =>
        issues.Add(new LmuSaveIssue(kind, path, detail));

    private sealed class CategoryNameComparer : IEqualityComparer<(LmuSaveCategory Category, string Name)>
    {
        public bool Equals((LmuSaveCategory Category, string Name) x, (LmuSaveCategory Category, string Name) y) =>
            x.Category == y.Category && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((LmuSaveCategory Category, string Name) obj) =>
            HashCode.Combine(obj.Category, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
