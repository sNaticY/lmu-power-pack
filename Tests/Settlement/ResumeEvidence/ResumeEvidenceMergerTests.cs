using System.Globalization;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;
using LMUPowerPack.Settlement.ResumeEvidence;
using LMUPowerPack.Tests.Settlement.RealFacts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.ResumeEvidence;

public sealed class ResumeEvidenceMergerTests
{
    private const string Player = "Player";

    [Fact]
    public void TerminalLapsReplaceParentLapsAndParentRollbackSuffixIsDropped()
    {
        var parent = RaceXml(1, Stream(Contact("1", 10), Contact("9", 60)));
        var child = RaceXml(10, Stream(Contact("1", 10), Contact("2", 60)));

        var result = Merge(
            Identity(),
            Segment(parent, "A", 100),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));

        Assert.True(result.IsReady);
        Assert.Equal(10, result.TerminalLaps.Length);
        Assert.Equal(10, result.TerminalCompletedLaps);
        Assert.Equal(2, result.MergedEvents.Length);
        Assert.Equal("A", result.MergedEvents[0].EvidenceSha256);
        Assert.Equal("B", result.MergedEvents[1].EvidenceSha256);
        Assert.Equal(2, result.MergedEvents[0].Sources.Length);
        Assert.Contains(result.MergedEvents[0].Sources,
            source => source.EvidenceSha256 == "A");
        Assert.Contains(result.MergedEvents[0].Sources,
            source => source.EvidenceSha256 == "B");
        Assert.Single(result.MergedEvents[1].Sources);
        Assert.DoesNotContain(result.MergedEvents, item => item.Event.RawText.Contains("(9)"));
        Assert.Equal(34, result.Records.Length); // 10 laps * 3 corners + two contacts (2x each)
        Assert.True(result.TerminalEvidence!.IsTerminal);
        Assert.Equal("B", result.TerminalEvidence.Sha256);
        Assert.Single(result.Checkpoints);
    }

    [Fact]
    public void CheckpointBoundaryKeepsChildEventAtCheckpoint()
    {
        var parent = RaceXml(1, Stream(Contact("1", 50)));
        var child = RaceXml(1, Stream(Contact("1", 50)));

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));

        Assert.True(result.IsReady);
        Assert.Single(result.MergedEvents);
        Assert.Equal("B", result.MergedEvents[0].EvidenceSha256);
        Assert.Equal(5, result.Records.Length);
    }

    [Fact]
    public void CheckpointPrefixLapStartConflictIsBlocked()
    {
        var parent = RaceXmlWithStarts([0, 100], Stream(Contact("1", 10)));
        var child = RaceXmlWithStarts([50, 100], Stream(Contact("1", 10)));

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 150)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void IntermediatePrefixLapStartConflictIsBlocked()
    {
        var parent = RaceXmlWithStarts([0, 100], Stream());
        var middle = RaceXmlWithStarts([50, 100], Stream());
        var terminal = RaceXmlWithStarts([50, 100, 200], Stream());

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(middle, "B", 200, new ResumeCheckpointReference("save-1", 150)),
            Segment(terminal, "C", 300, new ResumeCheckpointReference("save-2", 300)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void CheckpointAfterNonRetainedLapStartChangeRemainsReady()
    {
        var parent = RaceXmlWithStarts([0, 100, 200], Stream(Contact("1", 130)));
        var child = RaceXmlWithStarts([0, 100, 250], Stream(Contact("1", 130)));

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 150)));

        Assert.True(result.IsReady);
        Assert.Equal(3, result.TerminalLaps.Length);
        Assert.Equal(11, result.Records.Length); // 9 corners + one contact (2x)
        Assert.Equal("CCCCCCXXCCC", string.Concat(result.Records.Select(record =>
            record.Kind == SafetyRecordKind.Corner ? "C" : "X")));
    }

    [Fact]
    public void ChildMovingCommonLapStartIntoPrefixIsBlocked()
    {
        var parent = RaceXmlWithStarts([0, 100, 200], Stream(Contact("1", 130)));
        var child = RaceXmlWithStarts([0, 100, 120], Stream(Contact("1", 130)));

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 150)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void CommonLapAtCheckpointBoundaryMayChange()
    {
        var parent = RaceXmlWithStarts([0, 100, 150], Stream());
        var child = RaceXmlWithStarts([0, 100, 200], Stream());

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 150)));

        Assert.True(result.IsReady);
        Assert.Equal(3, result.TerminalLaps.Length);
        Assert.Equal(9, result.Records.Length);
    }

    [Fact]
    public void PostToPrefixConflictPropagatesThroughMultipleEdges()
    {
        var first = RaceXmlWithStarts([0, 100, 200], Stream());
        var middle = RaceXmlWithStarts([0, 100, 200], Stream());
        var terminal = RaceXmlWithStarts([0, 100, 120], Stream());

        var result = Merge(
            Identity(),
            Segment(first, "A"),
            Segment(middle, "B", 200, new ResumeCheckpointReference("save-1", 100)),
            Segment(terminal, "C", 300, new ResumeCheckpointReference("save-2", 150)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void SameFileDuplicateContactIsRetained()
    {
        var xml = RaceXml(1, Stream(Contact("1", 60), Contact("1", 60)));

        var result = Merge(Identity(), Segment(xml, "A"));

        Assert.True(result.IsReady);
        Assert.Equal(2, result.MergedEvents.Length);
        Assert.Equal(7, result.Records.Length); // 3 corners + two contacts (2x each)
        Assert.All(result.MergedEvents, item => Assert.Single(item.Sources));
        Assert.Equal(0, result.MergedEvents[0].OriginalSourceOrdinal);
        Assert.Equal(1, result.MergedEvents[1].OriginalSourceOrdinal);
    }

    [Fact]
    public void ExactEvidenceHashReplayDoesNotAddEvents()
    {
        var segment = Segment(RaceXml(1, Stream(Contact("1", 60))), "A");

        var result = Merge(Identity(), segment, segment);

        Assert.True(result.IsReady);
        Assert.Single(result.EvidenceReferences);
        Assert.Single(result.MergedEvents);
        Assert.Single(result.MergedEvents[0].Sources);
        Assert.Empty(result.Checkpoints);
        Assert.Equal(5, result.Records.Length); // 3 corners + one contact (2x)
    }

    [Fact]
    public void SameHashDifferentContentLengthOrCheckpointContextConflicts()
    {
        var parent = Observe(RaceXml(1, Stream(Contact("1", 10))), "A");
        var differentContent = Observe(RaceXml(1, Stream(Contact("2", 10))), "A");
        var differentLength = parent with { EvidenceLength = 101 };
        var differentContext = parent;

        var content = Merge(Identity(), new(parent, null), new(differentContent, null));
        var length = Merge(Identity(), new(parent, null), new(differentLength, null));
        var context = Merge(
            Identity(),
            new(parent, null),
            new(differentContext, new ResumeCheckpointReference("save-1", 10)));

        Assert.Contains(ResumeEvidenceIssue.EvidenceConflict, content.Issues);
        Assert.Contains(ResumeEvidenceIssue.EvidenceConflict, length.Issues);
        Assert.Contains(ResumeEvidenceIssue.EvidenceConflict, context.Issues);
        Assert.False(content.IsReady);
        Assert.False(length.IsReady);
        Assert.False(context.IsReady);
        Assert.Empty(content.Records);
        Assert.Empty(length.Records);
        Assert.Empty(context.Records);
    }

    [Fact]
    public void CanonicalAttributeOrderDeduplicatesInheritedPrefix()
    {
        const string text = "Player(0) reported contact (1) with Immovable";
        var parent = RaceXml(1,
            $"<Stream><Incident et=\"10\" a=\"1\" b=\"2\">{text}</Incident></Stream>");
        var child = RaceXml(1,
            $"<Stream><Incident b=\"2\" a=\"1\" et=\"10\">{text}</Incident></Stream>");

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));

        Assert.True(result.IsReady);
        Assert.Single(result.MergedEvents);
        Assert.Equal("A", result.MergedEvents[0].EvidenceSha256);
    }

    [Fact]
    public void SameTimeEventsKeepSelectedBranchAndXmlOrder()
    {
        var xml = RaceXml(1, Stream(Contact("1", 10), Contact("2", 10)));

        var result = Merge(Identity(), Segment(xml, "A"));

        Assert.True(result.IsReady);
        Assert.Equal(2, result.MergedEvents.Length);
        Assert.Contains("(1)", result.MergedEvents[0].Event.RawText);
        Assert.Contains("(2)", result.MergedEvents[1].Event.RawText);
        Assert.True(result.MergedEvents[0].OriginalSourceOrdinal < result.MergedEvents[1].OriginalSourceOrdinal);
    }

    [Fact]
    public void MultipleCheckpointsUseTerminalLapsWithoutSumming()
    {
        var parent = RaceXml(3, Stream());
        var child = RaceXml(6, Stream());
        var terminal = RaceXml(10, Stream());

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 100)),
            Segment(terminal, "C", 300, new ResumeCheckpointReference("save-2", 500)));

        Assert.True(result.IsReady);
        Assert.Equal(10, result.TerminalLaps.Length);
        Assert.Equal(10, result.TerminalCompletedLaps);
        Assert.Equal(2, result.Checkpoints.Length);
        Assert.Equal(30, result.Records.Length);
        Assert.Equal("C", result.TerminalEvidence!.Sha256);
    }

    [Fact]
    public void InheritedPrefixOverflowOrMutationIsIssue()
    {
        var parent = RaceXml(1, Stream(Contact("1", 10)));
        var childOverflow = RaceXml(1, Stream(Contact("1", 10), Contact("1", 10)));
        const string text = "Player(0) reported contact (1) with Immovable";
        var mutatedParent = RaceXml(1, $"<Stream><Incident et=\"10\" a=\"1\">{text}</Incident></Stream>");
        var mutatedChild = RaceXml(1, $"<Stream><Incident et=\"10\" a=\"2\">{text}</Incident></Stream>");

        var overflow = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(childOverflow, "B", 200, new ResumeCheckpointReference("save-1", 50)));
        var mutation = Merge(
            Identity(),
            Segment(mutatedParent, "C"),
            Segment(mutatedChild, "D", 200, new ResumeCheckpointReference("save-1", 50)));

        Assert.Contains(ResumeEvidenceIssue.InheritedEventMismatch, overflow.Issues);
        Assert.Contains(ResumeEvidenceIssue.InheritedEventMismatch, mutation.Issues);
        Assert.False(overflow.IsReady);
        Assert.False(mutation.IsReady);
        Assert.Empty(overflow.Records);
        Assert.Empty(mutation.Records);
    }

    [Fact]
    public void ZeroLapTerminalKeepsXWithoutCorners()
    {
        var result = Merge(
            Identity(),
            Segment(RaceXml(0, Stream(Contact("1", 10))), "A"));

        Assert.True(result.IsReady);
        Assert.Empty(result.TerminalLaps);
        Assert.Equal(2, result.Records.Length);
        Assert.DoesNotContain(result.Records, record => record.Kind == SafetyRecordKind.Corner);
    }

    [Fact]
    public void TailAfterLastLapKeepsXWithoutExtraCorner()
    {
        var result = Merge(
            Identity(),
            Segment(RaceXml(1, Stream(Contact("1", 60))), "A"));

        Assert.True(result.IsReady);
        Assert.Equal(5, result.Records.Length); // 3 corners + one tail contact (2x)
        Assert.Equal(3, result.Records.Count(record => record.Kind == SafetyRecordKind.Corner));
        Assert.Equal(2, result.Records.Count(record => record.Kind == SafetyRecordKind.X));
    }

    [Fact]
    public void UnsupportedReaderVersionAndTrackMismatchAreIssues()
    {
        var wrongVersion = Observe(RaceXml(1, Stream()), "A") with { ReaderVersion = "future-reader" };
        var wrongTrack = Observe(RaceXml(1, Stream(), trackData: @"C:\LMU\Other\layout.mas"), "B");

        var versionResult = Merge(Identity(), new ResumeEvidenceSegment(wrongVersion, null));
        var trackResult = Merge(Identity(), new ResumeEvidenceSegment(wrongTrack, null));

        Assert.Contains(ResumeEvidenceIssue.UnsupportedReaderVersion, versionResult.Issues);
        Assert.Contains(ResumeEvidenceIssue.IdentityMismatch, trackResult.Issues);
        Assert.False(versionResult.IsReady);
        Assert.False(trackResult.IsReady);
        Assert.Empty(versionResult.Records);
        Assert.Empty(trackResult.Records);
    }

    [Fact]
    public void IdentityMismatchUnknownTimeAndCheckpointErrorsAreIssues()
    {
        var mismatched = Merge(
            Identity(),
            Segment(RaceXml(1, Stream(), player: "Other"), "A"));
        var unknownTime = Merge(
            Identity(),
            Segment(RaceXml(1, "<Stream><Incident>Player(0) reported contact (1) with Immovable</Incident></Stream>"), "A"));
        var unknownResolution = Merge(
            Identity(),
            Segment(RaceXml(1, "<Stream>" + RealFactsTestData.TrackLimit("10", "Player", "Bogus") + "</Stream>"), "E"));
        var missing = Merge(
            Identity(),
            Segment(RaceXml(1, Stream()), "A"),
            Segment(RaceXml(2, Stream()), "B", 200));
        var nonMonotonic = Merge(
            Identity(),
            Segment(RaceXml(1, Stream()), "A"),
            Segment(RaceXml(2, Stream()), "B", 200, new ResumeCheckpointReference("save-1", 100)),
            Segment(RaceXml(3, Stream()), "C", 300, new ResumeCheckpointReference("save-2", 80)));
        var invalidTime = Merge(
            Identity(),
            Segment(RaceXml(1, Stream()), "A"),
            Segment(RaceXml(2, Stream()), "B", 200, new ResumeCheckpointReference("save-1", double.NaN)));

        Assert.Contains(ResumeEvidenceIssue.IdentityMismatch, mismatched.Issues);
        Assert.False(mismatched.IsReady);
        Assert.Contains(RealFactsIssue.InvalidEventTime, unknownTime.P1Issues);
        Assert.Contains(ResumeEvidenceIssue.UnresolvedEventTime, unknownTime.Issues);
        Assert.Contains(RealFactsIssue.UnknownTrackLimitResolution, unknownResolution.P1Issues);
        Assert.False(unknownTime.IsReady);
        Assert.False(unknownResolution.IsReady);
        Assert.Contains(ResumeEvidenceIssue.MissingCheckpoint, missing.Issues);
        Assert.False(missing.IsReady);
        Assert.Contains(ResumeEvidenceIssue.BranchConflict, nonMonotonic.Issues);
        Assert.Contains(ResumeEvidenceIssue.InvalidCheckpointTime, invalidTime.Issues);
        Assert.False(nonMonotonic.IsReady);
        Assert.False(invalidTime.IsReady);
        Assert.Empty(mismatched.Records);
        Assert.Empty(unknownTime.Records);
        Assert.Empty(unknownResolution.Records);
        Assert.Empty(missing.Records);
        Assert.Empty(nonMonotonic.Records);
        Assert.Empty(invalidTime.Records);
    }

    [Fact]
    public void TerminalLapRegressionIsBranchConflictNotMax()
    {
        var parent = RaceXml(5, Stream());
        var child = RaceXml(4, Stream());

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 100)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
        Assert.Equal(4, result.TerminalLaps.Length);
    }

    [Fact]
    public void IntermediateCountRollbackIsRejectedEvenWhenLaterCountIncreases()
    {
        var parent = RaceXml(5, Stream());
        var middle = RaceXml(4, Stream());
        var terminal = RaceXml(6, Stream());

        var result = Merge(
            Identity(),
            Segment(parent, "A"),
            Segment(middle, "B", 200, new ResumeCheckpointReference("save-1", 100)),
            Segment(terminal, "C", 300, new ResumeCheckpointReference("save-2", 500)));

        Assert.Contains(ResumeEvidenceIssue.BranchConflict, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
        Assert.Equal(6, result.TerminalLaps.Length);
    }

    [Fact]
    public void NullFormalIdentityIsIssueWithoutDigestCrash()
    {
        var invalid = Identity() with { AttemptId = null!, SessionId = null! };

        var result = Merge(invalid, Segment(RaceXml(1, Stream()), "A"));

        Assert.Contains(ResumeEvidenceIssue.InvalidIdentity, result.Issues);
        Assert.False(result.IsReady);
        Assert.Empty(result.Records);
    }

    [Fact]
    public void DerivationDigestIsStableAndChangesWithEitherFormalIdentity()
    {
        var parent = RaceXml(1, Stream(Contact("1", 10)));
        var child = RaceXml(2, Stream(Contact("1", 10), Contact("2", 60)));
        var first = Merge(
            Identity(attemptId: "attempt-1", sessionId: "session-1"),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));
        var changedAttempt = Merge(
            Identity(attemptId: "attempt-2", sessionId: "session-1"),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));
        var changedSession = Merge(
            Identity(attemptId: "attempt-1", sessionId: "session-9"),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));
        var repeated = Merge(
            Identity(attemptId: "attempt-1", sessionId: "session-1"),
            Segment(parent, "A"),
            Segment(child, "B", 200, new ResumeCheckpointReference("save-1", 50)));

        Assert.NotNull(first.DerivationDigest);
        Assert.NotEqual(first.DerivationDigest, changedAttempt.DerivationDigest);
        Assert.NotEqual(first.DerivationDigest, changedSession.DerivationDigest);
        Assert.Equal(first.DerivationDigest, repeated.DerivationDigest);
        Assert.Equal(2, first.EvidenceReferences.Length);
        Assert.Equal(0, first.EvidenceReferences[0].Sequence);
        Assert.Equal(1, first.EvidenceReferences[1].Sequence);
        Assert.Equal(0, first.MergedEvents[0].OriginalSourceOrdinal);
        Assert.Equal(1, first.MergedEvents[1].OriginalSourceOrdinal);
        Assert.Equal(2, first.MergedEvents[0].Sources.Length);
    }

    private static ResumeEvidenceIdentity Identity(
        string attemptId = "attempt-1",
        string sessionId = "session-1",
        SessionKind kind = SessionKind.Race,
        string player = Player) =>
        new(attemptId, sessionId, kind, player, "veh-1", RealFactsTestData.TrackData, RealFactsTestData.Layout());

    private static ResumeEvidenceSegment Segment(
        string xml,
        string hash,
        long length = 100,
        ResumeCheckpointReference? checkpoint = null) =>
        new(Observe(xml, hash, length), checkpoint);

    private static RealSessionObservation Observe(string xml, string hash, long length = 100) =>
        RealFactsTestData.Observation(xml) with
        {
            EvidenceSha256 = hash,
            EvidenceLength = length,
        };

    private static ResumeEvidenceMergeResult Merge(
        ResumeEvidenceIdentity identity,
        params ResumeEvidenceSegment[] segments) =>
        ResumeEvidenceMerger.Merge(identity, segments);

    private static string RaceXml(int laps, string stream, string player = Player, string trackData = RealFactsTestData.TrackData) =>
        RaceXmlWithStarts(
            Enumerable.Range(0, laps).Select(index => index * 100).ToArray(),
            stream,
            player,
            trackData);

    private static string RaceXmlWithStarts(
        int[] starts,
        string stream,
        string player = Player,
        string trackData = RealFactsTestData.TrackData)
    {
        var lapXml = string.Concat(starts.Select((start, index) =>
            RealFactsTestData.Lap(index + 1, start.ToString(CultureInfo.InvariantCulture))));
        return RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(
                name: player,
                lapsField: starts.Length.ToString(CultureInfo.InvariantCulture),
                laps: lapXml),
            stream: stream,
            trackData: trackData);
    }

    private static string Stream(params string[] events) => "<Stream>" + string.Concat(events) + "</Stream>";

    private static string Contact(string id, double elapsed) =>
        RealFactsTestData.Incident(elapsed.ToString(CultureInfo.InvariantCulture),
            $"Player(0) reported contact ({id}) with Immovable");
}
