using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.RealFacts;

public sealed class RealSessionFactsNormalizerTests
{
    [Theory]
    [InlineData("157.6", "0", "CCCCCCCCCCCXCCCCCCCCCCC", true)]
    [InlineData("160.3954", "1", "CCCCCCCCCCCCCCCCCCCCCCX", false)]
    public void ExplicitOutLapCutKeepsUnknownStartAndPreservesBoundaryOrdering(
        string elapsed, string lapIndex, string sequence, bool assigned)
    {
        var xml = RealFactsTestData.Document(sessionTag: "Qualify",
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "--.---", "--.----")
                    + RealFactsTestData.Lap(2, "160.3954", "--.----")),
            stream: "<Stream>" + RealFactsTestData.TrackLimit(elapsed,
                text: "Invalid Lap Cut Track", attributes: $" Lap=\"{lapIndex}\"") + "</Stream>");
        var facts = RealFactsTestData.Ready(xml, turnCount: 11);

        Assert.True(facts.IsReady);
        Assert.Null(facts.Laps[0].StartElapsedTime);
        Assert.All(facts.Laps, lap => Assert.Null(lap.LapTime));
        Assert.Equal(sequence, RealFactsTestData.Sequence(facts));
        var cut = Assert.Single(facts.XEvents);
        Assert.Equal(1, cut.X);
        Assert.Equal(assigned ? RealXDisposition.AssignedLap : RealXDisposition.TailAfterLastLap, cut.Disposition);
        Assert.Equal(assigned ? (int?)1 : null, cut.AssignedLapNumber);
    }

    [Fact]
    public void UnknownOutLapDoesNotGuessThePositionOfEarlyContact()
    {
        var xml = RealFactsTestData.Document(sessionTag: "Qualify",
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "--.---") + RealFactsTestData.Lap(2, "160.3954")),
            stream: "<Stream>" + RealFactsTestData.Incident("157.6",
                "Player(0) reported contact (1) with Immovable") + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.False(facts.IsReady);
        Assert.Contains(RealFactsIssue.InvalidLapStart, facts.Issues);
        Assert.Equal(2, Assert.Single(facts.XEvents).X);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void CompletedLapsIncludeUntimedOutlapAndCornersPrecedeEachLapsX()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "3",
                laps: RealFactsTestData.Lap(1, "0", "--.----")
                    + RealFactsTestData.Lap(2, "100")
                    + RealFactsTestData.Lap(3, "150"))
                + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Player(0) reported contact (1) with Immovable")
                + RealFactsTestData.TrackLimit("20", "Player", "Warning")
                + RealFactsTestData.Incident("110", "Player(0) reported contact (2) with Immovable")
                + RealFactsTestData.TrackLimit("160", "Player", "No Further Action")
                + RealFactsTestData.Incident("170", "Other(1) reported contact (3) with Immovable")
                + RealFactsTestData.TrackLimit("180", "Other", "Warning")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Equal(3, facts.CompletedLapCount);
        Assert.Null(facts.Laps[0].LapTime);
        Assert.Equal(0d, facts.Laps[0].StartElapsedTime!.Value);
        Assert.Equal("CCCXXXCCCXXCCC", RealFactsTestData.Sequence(facts));
        Assert.Equal(4, facts.XEvents.Length);
        var nfa = Assert.Single(facts.XEvents, xEvent => xEvent.Kind == RealXKind.TrackLimitNoFurtherAction);
        Assert.Equal(0, nfa.X);
        Assert.Equal(RealXDisposition.TailAfterLastLap, nfa.Disposition);
    }

    [Fact]
    public void IdenticalSameTimestampIncidentsRemainIndependentTailX()
    {
        const string contact = "Player(0) reported contact (1) with Immovable";
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1",
                laps: RealFactsTestData.Lap(1, "50")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("60", contact)
                + RealFactsTestData.Incident("60", contact)
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Equal("CCCXXXX", RealFactsTestData.Sequence(facts));
        Assert.Equal(2, facts.XEvents.Length);
        Assert.All(facts.XEvents, xEvent =>
        {
            Assert.Equal(2, xEvent.X);
            Assert.Equal(RealXDisposition.TailAfterLastLap, xEvent.Disposition);
            Assert.Null(xEvent.AssignedLapNumber);
        });
    }

    [Fact]
    public void Same_vehicle_reports_merge_with_bounded_timing_and_preserve_the_original_evidence()
    {
        const string first = "Player(0) reported contact (76.93) with another vehicle Other(18)";
        const string repeat = "Player(0) reported contact (160.65) with another vehicle Other(18)";
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("80.4", first)
                + RealFactsTestData.Incident("80.4", repeat)
                + RealFactsTestData.Incident("80.7", repeat)
                + RealFactsTestData.Incident("80.8", "Player(0) reported contact (3) with another vehicle Third(21)")
                + RealFactsTestData.Incident("80.9", repeat)
                + RealFactsTestData.Incident("81.4", repeat)
                + RealFactsTestData.Incident("81.5", repeat)
                + RealFactsTestData.Incident("82.1", repeat)
                + RealFactsTestData.Incident("915.1", "Player(0) reported contact (4) with Immovable")
                + "</Stream>");
        var observation = RealFactsTestData.Observation(xml);
        var layout = RealFactsTestData.Layout();
        var current = RealSessionFactsNormalizer.Normalize(observation, layout);
        var legacy = RealSessionFactsNormalizer.Normalize(observation, layout, mergeContinuousContacts: false);

        Assert.True(current.IsReady);
        Assert.Equal("CCC" + new string('X', 10), RealFactsTestData.Sequence(current));
        Assert.Equal("CCC" + new string('X', 18), RealFactsTestData.Sequence(legacy));
        Assert.Equal(legacy.XEvents.ToArray(), current.XEvents.ToArray());
    }

    [Fact]
    public void ZeroCompletedLapsWithEventsProducesTailXWithoutCorners()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Player(0) reported contact (1) with Immovable")
                + RealFactsTestData.TrackLimit("20", "Player", "Warning")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Equal(0, facts.CompletedLapCount);
        Assert.Equal("XXX", RealFactsTestData.Sequence(facts));
        Assert.DoesNotContain(facts.SafetyRecords, record => record.Kind == SafetyRecordKind.Corner);
        Assert.All(facts.XEvents, xEvent =>
        {
            Assert.Equal(RealXDisposition.TailAfterLastLap, xEvent.Disposition);
            Assert.Null(xEvent.AssignedLapNumber);
        });
    }

    [Fact]
    public void ZeroLapsAndNoEventsProduceEmptyReadyRecords()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "0")));

        Assert.True(facts.IsReady);
        Assert.Equal(0, facts.CompletedLapCount);
        Assert.Empty(facts.SafetyRecords);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void SameTimestampAcrossIncidentAndTrackLimitsKeepsXmlOrder()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.TrackLimit("10", "Player", "Warning")
                + RealFactsTestData.Incident("10", "Player(0) reported contact (1) with Immovable")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.Equal("CCCXXX", RealFactsTestData.Sequence(facts));
        Assert.Equal(2, facts.XEvents.Length);
        Assert.Equal(RealXKind.TrackLimitWarning, facts.XEvents[0].Kind);
        Assert.Equal(RealXKind.Contact, facts.XEvents[1].Kind);
        Assert.True(facts.XEvents[0].SourceOrdinal < facts.XEvents[1].SourceOrdinal);
    }

    [Fact]
    public void WarningAndInvalidCutCountOneAndNfaZeroWithoutReadingNumericAttributes()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.TrackLimit("10", "Player", "Warning",
                    " WarningPoints=\"99\" CurrentPoints=\"99\" Resolution=\"4\"")
                + RealFactsTestData.TrackLimit("20", "Player", "Invalid Lap Cut Track",
                    " WarningPoints=\"9.75\" CurrentPoints=\"9.75\" Resolution=\"5\"")
                + RealFactsTestData.TrackLimit("30", "Player", "No Further Action",
                    " WarningPoints=\"0\" CurrentPoints=\"9.75\" Resolution=\"7\"")
                + RealFactsTestData.TrackLimit("40", "Player", "NFA",
                    " WarningPoints=\"0\" CurrentPoints=\"9.75\" Resolution=\"7\"")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Equal("CCCXX", RealFactsTestData.Sequence(facts));
        Assert.Equal(new int?[] { 1, 1, 0, 0 }, facts.XEvents.Select(xEvent => xEvent.X).ToArray());
        Assert.Equal("99", facts.XEvents[0].Attributes.Single(attribute => attribute.Name == "WarningPoints").Value);
        Assert.Equal("4", facts.XEvents[0].Attributes.Single(attribute => attribute.Name == "Resolution").Value);
    }

    [Theory]
    [InlineData("Penalty")]
    [InlineData("DriveThrough")]
    [InlineData("StopGo")]
    public void UnknownTrackLimitTextBlocksReady(string resolution)
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.TrackLimit("10", "Player", resolution)
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.Contains(RealFactsIssue.UnknownTrackLimitResolution, facts.Issues);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.UnknownTrackLimit, xEvent.Kind);
        Assert.Null(xEvent.X);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void MissingMismatchedOrInvalidLayoutBlocksButRetainsObservation()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")));

        var missing = RealFactsTestData.Facts(xml, null);
        Assert.Contains(RealFactsIssue.MissingLayout, missing.Issues);
        Assert.Equal(1, missing.CompletedLapCount);
        Assert.Single(missing.Laps);
        Assert.Empty(missing.SafetyRecords);

        var mismatch = RealFactsTestData.Facts(xml, RealFactsTestData.Layout(@"C:\LMU\other-layout.mas"));
        Assert.Contains(RealFactsIssue.LayoutMismatch, mismatch.Issues);
        Assert.False(mismatch.LayoutMatch.IsMatch);
        Assert.Equal(RealFactsTestData.TrackData, mismatch.LayoutMatch.ObservedTrackData);
        Assert.Empty(mismatch.SafetyRecords);

        var invalid = RealFactsTestData.Facts(xml,
            new TrackLayoutFacts("test", 0, "source", RealFactsVersions.ReaderVersion, RealFactsTestData.TrackData));
        Assert.Contains(RealFactsIssue.InvalidLayout, invalid.Issues);
        Assert.False(invalid.IsReady);
    }

    [Fact]
    public void EmptyLayoutFieldsAreInvalid()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")));
        var layouts = new[]
        {
            new TrackLayoutFacts("", 3, "source", RealFactsVersions.ReaderVersion, RealFactsTestData.TrackData),
            new TrackLayoutFacts("test", 3, "", RealFactsVersions.ReaderVersion, RealFactsTestData.TrackData),
            new TrackLayoutFacts("test", 3, "source", "", RealFactsTestData.TrackData),
            new TrackLayoutFacts("test", 3, "source", RealFactsVersions.ReaderVersion, "")
        };

        Assert.All(layouts, layout =>
            Assert.Contains(RealFactsIssue.InvalidLayout, RealFactsTestData.Facts(xml, layout).Issues));
    }

    [Fact]
    public void MonzaGrandPrix11UsesExplicitTrackDataAndCountsElevenCorners()
    {
        var layout = RealTrackLayouts.MonzaGrandPrix11(RealFactsTestData.MonzaTrackData);
        Assert.Equal("monza-gp", layout.LayoutKey);
        Assert.Equal(11, layout.TurnCount);
        Assert.Equal(RealTrackLayouts.MonzaGrandPrixSource, layout.Source);
        Assert.Equal(RealFactsVersions.ReaderVersion, layout.RulesVersion);
        Assert.Equal(RealFactsTestData.MonzaTrackData, layout.RequiredTrackData);

        var xml = RealFactsTestData.Document(
            trackData: RealFactsTestData.MonzaTrackData,
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")));
        var facts = RealFactsTestData.Facts(xml, layout);

        Assert.True(facts.IsReady);
        Assert.Equal(11, facts.SafetyRecords.Count(record => record.Kind == SafetyRecordKind.Corner));

        Assert.Throws<ArgumentException>(() => RealTrackLayouts.MonzaGrandPrix11(" "));
    }

    [Fact]
    public void EventsBeforeFirstLapStartPrecedeTheFirstCornerBlock()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "100")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("50", "Player(0) reported contact (1) with Immovable")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Equal("XXCCC", RealFactsTestData.Sequence(facts));
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXDisposition.BeforeFirstLap, xEvent.Disposition);
        Assert.Null(xEvent.AssignedLapNumber);
    }

    [Fact]
    public void ExplicitConversionRequiresReadyFactsAndDoesNotAppendDnfX()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")));
        var facts = RealFactsTestData.Ready(xml);
        var safety = facts.ToSafetyFacts(new SessionId("session-1"), hasFinalDnf: true);

        Assert.Equal(facts.SafetyRecords.ToArray(), safety.Records.ToArray());
        Assert.Equal(3, safety.Records.Count);
        Assert.Equal(FactSource.VerifiedLmu, safety.Source);
        Assert.True(safety.HasFinalDnf);

        var blocked = RealFactsTestData.Facts(xml, null);
        Assert.Throws<InvalidOperationException>(
            () => blocked.ToSafetyFacts(new SessionId("session-2"), hasFinalDnf: false));
    }
}
