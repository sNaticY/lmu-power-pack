using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.SaveRefresh;

public sealed class LmuSaveMatcherTests
{
    [Fact]
    public void UniqueNewMidSessionSaveMatches()
    {
        var save = EligibleObservation();
        var entry = LmuSaveTestData.Entry(
            "new.json", save, sha: "NEW", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(10));
        var snapshot = LmuSaveTestData.Scan([entry]);
        var baseline = LmuSaveTestData.Baseline([]);
        var input = LmuSaveTestData.Input(snapshot, baseline, expectedCar: "88_25_PROTEFF5EDCF");

        var result = LmuSaveMatcher.Match(input);

        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, result.Outcome);
        Assert.Same(entry, result.Matched);
        Assert.Equal(LmuSaveFingerprints.Entry(entry), result.MatchedFingerprint);
        Assert.Equal(snapshot.SetDigest, result.SnapshotDigest);
        Assert.Equal(baseline.SetDigest, result.BaselineFingerprint);
        Assert.Equal("test-mapping-v1", result.MappingProfileVersion);
        Assert.Equal("freeze-v1", result.FrozenConfigDigest);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.Eligible);
        Assert.True(result.CanSaveProgress);
        Assert.False(result.CanConfirmFinalDnf);
    }

    [Fact]
    public void BaselineUnchangedSameBytesWithChangedMtimeIsNoMatch()
    {
        var old = LmuSaveTestData.Entry(
            "old.json", EligibleObservation(), sha: "SAME", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(-20));
        var baseline = LmuSaveTestData.Baseline([old]);
        var snapshotEntry = old with { LastWriteTimeUtc = LmuSaveTestData.DefaultAttemptStart.AddMinutes(10) };
        var snapshot = LmuSaveTestData.Scan([snapshotEntry]);

        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(snapshot, baseline));

        Assert.Equal(LmuSaveMatchOutcome.NoMatch, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.BaselineUnchanged);
        Assert.True(result.CanConfirmFinalDnf);
    }

    [Fact]
    public void BaselineSameContentUnderNewNameIsNotNew()
    {
        var old = LmuSaveTestData.Entry(
            "old.json", EligibleObservation(), sha: "SAME", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(-20));
        var copy = LmuSaveTestData.Entry(
            "copy.json", EligibleObservation(), sha: "SAME", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(10));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([copy]), LmuSaveTestData.Baseline([old])));

        Assert.Equal(LmuSaveMatchOutcome.NoMatch, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.BaselineUnchanged);
    }

    [Fact]
    public void NewOrChangedFilesAfterAttemptMatch()
    {
        var baselineEntry = LmuSaveTestData.Entry(
            "changed.json", EligibleObservation(), sha: "OLD", length: 900,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(-20));
        var baseline = LmuSaveTestData.Baseline([baselineEntry]);
        var changed = baselineEntry with
        {
            Sha256 = "NEW",
            Length = 1000,
            LastWriteTimeUtc = LmuSaveTestData.DefaultAttemptStart.AddMinutes(10)
        };
        var changedResult = LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([changed]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, changedResult.Outcome);

        var newEntry = LmuSaveTestData.Entry(
            "new.json", EligibleObservation(), sha: "NEW-NEW", length: 1100,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(11));
        var newResult = LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([newEntry]), LmuSaveTestData.Baseline([])));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, newResult.Outcome);
    }

    [Fact]
    public void BackupFinishedEtZeroAndOldEntriesAreNoMatch()
    {
        var attemptStart = LmuSaveTestData.DefaultAttemptStart;
        var baseline = LmuSaveTestData.Baseline([]);

        var backup = LmuSaveTestData.Entry(
            "backup.json", EligibleObservation(), category: LmuSaveCategory.Backup,
            sha: "B", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([backup]), baseline)).Outcome);

        var finished = LmuSaveTestData.Entry(
            "finished.json", EligibleObservation(sessionFinished: true),
            sha: "F", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([finished]), baseline)).Outcome);

        var zeroEt = LmuSaveTestData.Entry(
            "zero.json", EligibleObservation(sessionET: 0),
            sha: "Z", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([zeroEt]), baseline)).Outcome);

        var old = LmuSaveTestData.Entry(
            "old.json", EligibleObservation(), sha: "O", length: 1000,
            lastWrite: attemptStart.AddMinutes(-1));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([old]), baseline)).Outcome);

        var sceneMismatch = LmuSaveTestData.Entry(
            "scene.json", EligibleObservation(scene: "OTHER"),
            sha: "S", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([sceneMismatch]), baseline)).Outcome);
    }

    [Fact]
    public void Race_start_backup_requires_exact_native_identity_and_is_not_an_old_checkpoint()
    {
        var checkpoint = LmuSaveTestData.Entry("race-start.json", EligibleObservation(sessionET: 0),
            category: LmuSaveCategory.Backup, sha: "START", lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var input = LmuSaveTestData.Input(LmuSaveTestData.Scan([checkpoint]), LmuSaveTestData.Baseline([]))
            with { ExpectedNativeSessionId = 1 };
        Assert.True(LmuSaveMatcher.Match(input).CanSaveProgress);
        Assert.Equal(LmuSaveMatchOutcome.NoMatch, LmuSaveMatcher.Match(input with { ExpectedNativeSessionId = 2 }).Outcome);
        var old = checkpoint with { LastWriteTimeUtc = LmuSaveTestData.DefaultAttemptStart.AddMinutes(-1) };
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(input with { Snapshot = LmuSaveTestData.Scan([old]) }).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(input with { Baseline = LmuSaveTestData.Baseline([checkpoint]) }).Outcome);
    }

    [Fact]
    public void SameSceneVehicleOrDurationConflictIsIncomplete()
    {
        var baseline = LmuSaveTestData.Baseline([]);
        var attemptStart = LmuSaveTestData.DefaultAttemptStart;

        var vehicleMismatch = LmuSaveTestData.Entry(
            "vehicle.json", EligibleObservation(vehicle: "OTHER"),
            sha: "V", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        var vehicleResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([vehicleMismatch]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, vehicleResult.Outcome);
        Assert.Contains(vehicleResult.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.VehicleMismatch);
        Assert.False(vehicleResult.CanConfirmFinalDnf);

        var durationMismatch = LmuSaveTestData.Entry(
            "duration.json", EligibleObservation(raceTime: 25),
            sha: "D", length: 1000, lastWrite: attemptStart.AddMinutes(5));
        var durationResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([durationMismatch]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, durationResult.Outcome);
        Assert.Contains(durationResult.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.DurationMismatch);
        Assert.False(durationResult.CanConfirmFinalDnf);
    }

    [Fact]
    public void TimeBoundariesAreInclusiveAndFutureWriteIsIncomplete()
    {
        var baseline = LmuSaveTestData.Baseline([]);

        var atStart = LmuSaveTestData.Entry(
            "start.json", EligibleObservation(), sha: "START", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart);
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([atStart]), baseline)).Outcome);

        var atScan = LmuSaveTestData.Entry(
            "scan.json", EligibleObservation(), sha: "SCAN", length: 1000,
            lastWrite: LmuSaveTestData.DefaultScanTime);
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([atScan]), baseline)).Outcome);

        var before = LmuSaveTestData.Entry(
            "before.json", EligibleObservation(), sha: "BEFORE", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddTicks(-1));
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(LmuSaveTestData.Input(
                LmuSaveTestData.Scan([before]), baseline)).Outcome);

        var after = LmuSaveTestData.Entry(
            "after.json", EligibleObservation(), sha: "AFTER", length: 1000,
            lastWrite: LmuSaveTestData.DefaultScanTime.AddTicks(1));
        var afterResult = LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([after]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, afterResult.Outcome);
        Assert.Contains(afterResult.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.ConflictingTimestamp);
    }

    [Fact]
    public void MissingOrLateBaselineIsIncomplete()
    {
        var snapshot = LmuSaveTestData.Scan([LmuSaveTestData.Entry(
            "new.json", EligibleObservation(), sha: "N", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5))]);

        var missing = LmuSaveMatcher.Match(LmuSaveTestData.Input(snapshot, null));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, missing.Outcome);
        Assert.Contains(missing.Issues, issue => issue.Kind == LmuSaveIssueKind.MissingBaseline);

        var late = LmuSaveTestData.Baseline([], capturedAt: LmuSaveTestData.DefaultAttemptStart.AddMinutes(1));
        var lateResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(snapshot, late));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, lateResult.Outcome);
        Assert.Contains(lateResult.Issues,
            issue => issue.Kind == LmuSaveIssueKind.BaselineAfterAttemptStart);

        var incomplete = LmuSaveTestData.Baseline([]) with { CapturedAtUtc = default };
        var incompleteResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(snapshot, incomplete));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, incompleteResult.Outcome);
        Assert.Contains(incompleteResult.Issues,
            issue => issue.Kind == LmuSaveIssueKind.IncompleteBaseline);
    }

    [Fact]
    public void FileWrittenDuringScanWindowIsAllowedButAfterCompletionIsIncomplete()
    {
        var baseline = LmuSaveTestData.Baseline([]);
        var start = LmuSaveTestData.DefaultScanTime;
        var end = start.AddMinutes(10);

        var during = LmuSaveTestData.Entry(
            "during.json", EligibleObservation(), sha: "DURING", length: 1000,
            lastWrite: start.AddMinutes(5));
        var duringResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([during], scannedAt: start, completedAt: end), baseline));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, duringResult.Outcome);

        var after = LmuSaveTestData.Entry(
            "after.json", EligibleObservation(), sha: "AFTER", length: 1000,
            lastWrite: end.AddTicks(1));
        var afterResult = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([after], scannedAt: start, completedAt: end), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, afterResult.Outcome);
        Assert.Contains(afterResult.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.ConflictingTimestamp);
    }

    [Fact]
    public void MultipleEligibleEntriesAreAmbiguous()
    {
        var first = LmuSaveTestData.Entry(
            "a.json", EligibleObservation(), sha: "A", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var second = LmuSaveTestData.Entry(
            "b.json", EligibleObservation(), sha: "B", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(6));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([first, second]), LmuSaveTestData.Baseline([])));

        Assert.Equal(LmuSaveMatchOutcome.Ambiguous, result.Outcome);
        Assert.Equal(2, result.Assessments.Count(
            assessment => assessment.Classification == LmuSaveCandidateClass.Eligible));
        Assert.False(result.CanSaveProgress);
        Assert.False(result.CanConfirmFinalDnf);
    }

    [Fact]
    public void CorruptPotentiallyRelevantEntryIsCorrupt()
    {
        var corrupt = LmuSaveTestData.Entry(
            "bad.json", null, sha: "BAD", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([corrupt]), LmuSaveTestData.Baseline([])));

        Assert.Equal(LmuSaveMatchOutcome.Corrupt, result.Outcome);
        Assert.False(result.CanSaveProgress);
        Assert.False(result.CanConfirmFinalDnf);

        var corruptSnapshot = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([], LmuSaveScanStatus.Corrupt), LmuSaveTestData.Baseline([])));
        Assert.Equal(LmuSaveMatchOutcome.Corrupt, corruptSnapshot.Outcome);
        var incompleteSnapshot = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([], LmuSaveScanStatus.Incomplete), LmuSaveTestData.Baseline([])));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, incompleteSnapshot.Outcome);
    }

    [Fact]
    public void IncompleteCandidateBlocksUniqueOrNoMatch()
    {
        var eligible = LmuSaveTestData.Entry(
            "eligible.json", EligibleObservation(), sha: "E", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var missingScene = LmuSaveTestData.Entry(
            "missing.json", EligibleObservation(scene: null), sha: "M", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(6));
        var baseline = LmuSaveTestData.Baseline([]);

        var withEligible = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([eligible, missingScene]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, withEligible.Outcome);
        Assert.False(withEligible.CanSaveProgress);

        var onlyMissing = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([missingScene]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, onlyMissing.Outcome);
        Assert.Contains(onlyMissing.Issues,
            issue => issue.Kind == LmuSaveIssueKind.IncompleteCandidate);
    }

    [Fact]
    public void MissingMappingOrIdentityIsIncomplete()
    {
        var snapshot = LmuSaveTestData.Scan([LmuSaveTestData.Entry(
            "new.json", EligibleObservation(), sha: "N", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5))]);
        var baseline = LmuSaveTestData.Baseline([]);

        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, expectedScene: "")).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, expectedDuration: double.NaN)).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, expectedDuration: double.PositiveInfinity)).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, mappingProfile: "")).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, attemptId: "")).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(snapshot, baseline, frozenConfig: "")).Outcome);
    }

    [Fact]
    public void CompleteEmptyWithNoCandidateIsNoMatch()
    {
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([]), LmuSaveTestData.Baseline([])));

        Assert.Equal(LmuSaveMatchOutcome.NoMatch, result.Outcome);
        Assert.Empty(result.Assessments);
        Assert.True(result.CanConfirmFinalDnf);
        Assert.False(result.CanSaveProgress);
    }

    [Fact]
    public void GridClueIsOptionalButConflictBlocks()
    {
        var baseline = LmuSaveTestData.Baseline([]);
        var matching = LmuSaveTestData.Entry(
            "grid.json", EligibleObservation(grid: ["88_25_PROTEFF5EDCF", "OTHER"]),
            sha: "G", length: 1000, lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([matching]), baseline,
                expectedCar: "88_25_PROTEFF5EDCF")).Outcome);

        var conflict = LmuSaveTestData.Entry(
            "conflict.json", EligibleObservation(grid: ["OTHER"]),
            sha: "C", length: 1000, lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var conflictResult = LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([conflict]), baseline,
                expectedCar: "88_25_PROTEFF5EDCF"));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, conflictResult.Outcome);
        Assert.Contains(conflictResult.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.ConflictingMetadata);

        var noGrid = LmuSaveTestData.Entry(
            "nogrid.json", EligibleObservation(), sha: "NG", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([noGrid]), baseline,
                expectedCar: "88_25_PROTEFF5EDCF")).Outcome);
    }

    [Fact]
    public void BoundNativeSessionIdSelectsWeekendButCurrentSessionIsNotAnIdentity()
    {
        var baseline = LmuSaveTestData.Baseline([]);
        var first = LmuSaveTestData.Entry(
            "a.json", EligibleObservation(uniqueSessionId: 1), sha: "A", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var second = LmuSaveTestData.Entry(
            "b.json", EligibleObservation(uniqueSessionId: 2), sha: "B", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(6));
        var ambiguous = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([first, second]), baseline));
        Assert.Equal(LmuSaveMatchOutcome.Ambiguous, ambiguous.Outcome);
        var bound = LmuSaveTestData.Input(LmuSaveTestData.Scan([first, second]), baseline)
            with { ExpectedNativeSessionId = 1 };
        var exact = LmuSaveMatcher.Match(bound);
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, exact.Outcome);
        Assert.Equal("a.json", exact.Matched!.Name);
        Assert.Contains(exact.Assessments, assessment => assessment.Classification == LmuSaveCandidateClass.NativeSessionMismatch);
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(bound with { ExpectedNativeSessionId = 3 }).Outcome);
        Assert.Equal(LmuSaveMatchOutcome.NoMatch,
            LmuSaveMatcher.Match(bound with { Kind = SessionKind.Qualifying }).Outcome);
        var unknown = LmuSaveTestData.Entry("unknown.json", EligibleObservation(uniqueSessionId: null),
            sha: "U", length: 1000, lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.Incomplete, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([unknown]), baseline) with { ExpectedNativeSessionId = 1 }).Outcome);

        var weirdCurrentSession = LmuSaveTestData.Entry(
            "weird.json", EligibleObservation(currentSession: 999), sha: "W", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, LmuSaveMatcher.Match(
            LmuSaveTestData.Input(LmuSaveTestData.Scan([weirdCurrentSession]), baseline)).Outcome);
    }

    [Theory]
    [InlineData(SessionKind.Race, 20)]
    [InlineData(SessionKind.Qualifying, 10)]
    [InlineData(SessionKind.Practice, 30)]
    public void KindSelectsExactDuration(SessionKind kind, double expectedDuration)
    {
        var entry = LmuSaveTestData.Entry(
            "duration.json", EligibleObservation(), sha: "D", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([entry]), LmuSaveTestData.Baseline([]),
            kind: kind, expectedDuration: expectedDuration));

        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, result.Outcome);
    }

    [Fact]
    public void RaceDurationDoesNotUseQualifyingLength()
    {
        var entry = LmuSaveTestData.Entry(
            "race.json", EligibleObservation(raceTime: 20, qualifyingLength: 10),
            sha: "R", length: 1000, lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([entry]), LmuSaveTestData.Baseline([]),
            kind: SessionKind.Race, expectedDuration: 10));

        Assert.Equal(LmuSaveMatchOutcome.Incomplete, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.DurationMismatch);
    }

    [Fact]
    public void OldBaselineWithMissingFieldsIsSafelyExcluded()
    {
        var old = LmuSaveTestData.Entry(
            "old.json", EligibleObservation(scene: null, vehicle: null),
            sha: "OLD", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(-20));
        var baseline = LmuSaveTestData.Baseline([old]);
        var snapshot = LmuSaveTestData.Scan([old with
        {
            LastWriteTimeUtc = LmuSaveTestData.DefaultAttemptStart.AddMinutes(10)
        }]);

        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(snapshot, baseline));

        Assert.Equal(LmuSaveMatchOutcome.NoMatch, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.BaselineUnchanged);
    }

    [Fact]
    public void BackupValidMidSessionEntryIsStillNotAMidSessionCandidate()
    {
        var backup = LmuSaveTestData.Entry(
            "backup.json", EligibleObservation(), category: LmuSaveCategory.Backup,
            sha: "B", length: 1000, lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([backup]), LmuSaveTestData.Baseline([])));

        Assert.Equal(LmuSaveMatchOutcome.NoMatch, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.BackupCategory);
    }

    [Fact]
    public void NewMissingSceneVehicleOrDurationIsIncomplete()
    {
        var baseline = LmuSaveTestData.Baseline([]);
        foreach (var save in new[]
                 {
                     EligibleObservation(scene: null),
                     EligibleObservation(vehicle: null, grid: ["GRID0"]),
                     EligibleObservation(raceTime: null),
                     EligibleObservation(sessionFinished: null),
                     EligibleObservation(sessionET: null)
                 })
        {
            var entry = LmuSaveTestData.Entry(
                "missing.json", save, sha: "M", length: 1000,
                lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5));
            var result = LmuSaveMatcher.Match(
                LmuSaveTestData.Input(LmuSaveTestData.Scan([entry]), baseline));
            Assert.Equal(LmuSaveMatchOutcome.Incomplete, result.Outcome);
        }
    }

    [Fact]
    public void MissingOtherKindDurationDoesNotBlockCurrentKind()
    {
        var read = LmuSaveReader.Read(LmuSaveTestData.Envelope(
            LmuSaveTestData.InnerJson(qualifyingLength: null, practiceLength: null)));
        Assert.NotNull(read.Save);
        Assert.Contains(read.Issues,
            issue => issue.Kind == LmuSaveIssueKind.MissingField
                     && issue.Path.Contains("qualifying length", StringComparison.Ordinal));
        var entry = LmuSaveTestData.Entry(
            "race.json", read.Save, sha: "R", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5), issues: read.Issues);

        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([entry]), LmuSaveTestData.Baseline([]),
            kind: SessionKind.Race, expectedDuration: 20));

        Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, result.Outcome);
    }

    [Fact]
    public void InvalidKnownFieldOnPotentialCandidateIsIncomplete()
    {
        var issues = ImmutableArray.Create(
            new LmuSaveIssue(LmuSaveIssueKind.InvalidField, "$.SessionPreset.Grid",
                "expected array"));
        var entry = LmuSaveTestData.Entry(
            "grid.json", EligibleObservation(), sha: "G", length: 1000,
            lastWrite: LmuSaveTestData.DefaultAttemptStart.AddMinutes(5), issues: issues);

        var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
            LmuSaveTestData.Scan([entry]), LmuSaveTestData.Baseline([])));

        Assert.Equal(LmuSaveMatchOutcome.Incomplete, result.Outcome);
        Assert.Contains(result.Assessments,
            assessment => assessment.Classification == LmuSaveCandidateClass.ConflictingMetadata);
    }

    private static LmuSaveObservation EligibleObservation(
        bool? sessionFinished = false,
        double? sessionET = 100,
        string? scene = "MONZAWEC",
        string? vehicle = "Proton Competition 2025 #88:LM",
        double? raceTime = 20,
        double? qualifyingLength = 10,
        double? practiceLength = 30,
        string[]? grid = null,
        long? uniqueSessionId = 1,
        int? currentSession = 10) =>
        LmuSaveTestData.Observation(
            sessionFinished,
            sessionET,
            scene,
            vehicle,
            raceTime,
            qualifyingLength,
            practiceLength,
            grid,
            uniqueSessionId,
            currentSession);
}
