using System.Security.Cryptography;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.RealFacts;

public sealed class RealSessionFactsReaderTests
{
    [Fact]
    public void CheckedInRaceFixtureRetainsObservationAndByteProvenance()
    {
        var bytes = File.ReadAllBytes(RealFactsTestData.FixturePath("race-multiclass.xml"));
        var observation = RealSessionFactsReader.Read(bytes);

        Assert.Equal(RealFactsVersions.ReaderVersion, observation.ReaderVersion);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), observation.EvidenceSha256);
        Assert.Equal(bytes.LongLength, observation.EvidenceLength);
        Assert.Equal(SessionKind.Race, observation.Kind);
        Assert.Equal("Sample Driver", observation.PlayerName);
        Assert.Equal(5, observation.LapsCompletedField);
        Assert.Equal(5, observation.Laps.Length);
        Assert.Equal(13, observation.XEvents.Length);
        Assert.Empty(observation.Issues);
    }

    [Fact]
    public void CheckedInPracticeFixtureKeepsObservationButDoesNotPretendReady()
    {
        var observation = RealFactsTestData.FixtureObservation("practice.xml");
        var facts = RealFactsTestData.FixtureFacts("practice.xml");

        Assert.Equal(SessionKind.Practice, observation.Kind);
        Assert.Equal(4, observation.LapsCompletedField);
        Assert.Equal(4, observation.Laps.Length);
        Assert.Equal(13, observation.XEvents.Length);
        Assert.Contains(observation.Laps, lap => lap.RawElapsedTime == "--.---" && lap.StartElapsedTime is null);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void CheckedInTrackLimitsFixtureCountsAllUntimedCompletedLaps()
    {
        var facts = RealFactsTestData.FixtureFacts("race-track-limits.xml");

        Assert.True(facts.IsReady);
        Assert.Equal(3, facts.CompletedLapCount);
        Assert.All(facts.Laps, lap => Assert.Null(lap.LapTime));
        Assert.Equal(9, facts.SafetyRecords.Count(record => record.Kind == SafetyRecordKind.Corner));
        Assert.Equal(22, facts.SafetyRecords.Count(record => record.Kind == SafetyRecordKind.X));
    }

    [Fact]
    public void CheckedInQualifyFixtureCountsOutLapWithoutInventingTimes()
    {
        var facts = RealFactsTestData.FixtureFacts("qualify-real.xml");

        Assert.Equal(SessionKind.Qualifying, facts.Kind);
        Assert.Equal(1, facts.CompletedLapCount);
        var lap = Assert.Single(facts.Laps);
        Assert.Null(lap.StartElapsedTime);
        Assert.Null(lap.LapTime);
        Assert.Equal("--.---", lap.RawElapsedTime);
        Assert.Empty(facts.Issues);
        Assert.Empty(facts.XEvents);
        Assert.True(facts.IsReady);
        Assert.Equal("CCC", RealFactsTestData.Sequence(facts));
    }

    [Theory]
    [InlineData("No Further Action", true)]
    [InlineData("Warning", false)]
    public void UntimedOutLapOnlySettlesWhenXOrderingIsUnambiguous(string action, bool ready)
    {
        var xml = RealFactsTestData.Document(sessionTag: "Qualify",
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "--.---", "--.----")
                    + RealFactsTestData.Lap(2, "361.5931", "--.----")),
            stream: "<Stream>" + RealFactsTestData.TrackLimit("120", text: action) + "</Stream>");
        var facts = RealFactsTestData.Ready(xml, turnCount: 11);

        Assert.Equal(ready, facts.IsReady);
        Assert.Null(facts.Laps[0].StartElapsedTime);
        Assert.All(facts.Laps, lap => Assert.Null(lap.LapTime));
        if (ready)
            Assert.Equal(22, facts.SafetyRecords.Count(record => record.Kind == SafetyRecordKind.Corner));
        else
        {
            Assert.Contains(RealFactsIssue.InvalidLapStart, facts.Issues);
            Assert.Empty(facts.SafetyRecords);
            Assert.Equal(1, Assert.Single(facts.XEvents).X);
        }
    }

    [Fact]
    public void OtherDriverRecordsAreIgnoredWithoutBecomingUnknown()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))
                + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Other(1) reported contact (100) with Immovable")
                + RealFactsTestData.TrackLimit("10", "Other", "Warning")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.Equal("CCC", RealFactsTestData.Sequence(facts));
    }

    [Fact]
    public void InvalidTimeOnOtherDriverEventsDoesNotBlockPlayerFacts()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))
                + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident(null, "Other(1) reported contact (100) with Immovable")
                + RealFactsTestData.TrackLimit(null, "Other", "Warning")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.DoesNotContain(RealFactsIssue.InvalidEventTime, facts.Issues);
    }

    [Fact]
    public void UnattributedIncidentBlocksInsteadOfCountingAsZero()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Ghost(9) reported contact (100) with Immovable")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.Contains(RealFactsIssue.UnattributedEvent, facts.Issues);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
        Assert.Null(xEvent.X);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void UnknownPlayerIncidentKindBlocksInsteadOfCountingAsZero()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Player(0) reported spin (1) with nothing")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.Contains(RealFactsIssue.UnknownIncidentKind, facts.Issues);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.UnknownIncident, xEvent.Kind);
        Assert.Null(xEvent.X);
        Assert.False(facts.IsReady);
    }

    [Fact]
    public void MissingAmbiguousOrDuplicatePlayersBlock()
    {
        var missing = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Other()), RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.MissingPlayer, missing.Issues);
        Assert.Empty(missing.Laps);
        Assert.Null(missing.LapsCompletedField);
        Assert.False(missing.IsReady);

        var ambiguous = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("P1", "0") + RealFactsTestData.Player("P2", "0")),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.AmbiguousPlayer, ambiguous.Issues);

        var duplicate = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("Same", "0") + RealFactsTestData.Other("Same", "0")),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.DuplicateDriverName, duplicate.Issues);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("x", false)]
    [InlineData("-1", false)]
    public void MissingOrInvalidLapCountFieldIsAnIssueWithoutZeroFallback(
        string? lapsField, bool expectMissing)
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: lapsField,
                laps: RealFactsTestData.Lap(1, "0")));
        var facts = RealFactsTestData.Facts(xml, RealFactsTestData.Layout());

        Assert.Contains(expectMissing ? RealFactsIssue.MissingLapCount : RealFactsIssue.InvalidLapCount,
            facts.Issues);
        Assert.Null(facts.LapsCompletedField);
        Assert.Equal(1, facts.CompletedLapCount);
        Assert.False(facts.IsReady);
    }

    [Fact]
    public void LapCountMismatchKeepsBothObservationsAndBlocks()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "3",
                laps: RealFactsTestData.Lap(1, "0") + RealFactsTestData.Lap(2, "100")));
        var facts = RealFactsTestData.Facts(xml, RealFactsTestData.Layout());

        Assert.Contains(RealFactsIssue.LapCountMismatch, facts.Issues);
        Assert.Equal(3, facts.LapsCompletedField);
        Assert.Equal(2, facts.CompletedLapCount);
        Assert.False(facts.IsReady);
    }

    [Fact]
    public void DuplicateLapsFieldStreamAndTrackDataAreStructuralIssues()
    {
        var duplicateLaps = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1",
                laps: RealFactsTestData.Lap(1, "0"), extra: "<Laps>1</Laps>")),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.DuplicateStructure, duplicateLaps.Issues);

        var duplicateStream = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1", laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream></Stream><Stream></Stream>"), RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.DuplicateStructure, duplicateStream.Issues);

        var duplicateTrackData = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1", laps: RealFactsTestData.Lap(1, "0")),
            extraResults: $"<TrackData>{RealFactsTestData.TrackData}</TrackData>"),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.DuplicateStructure, duplicateTrackData.Issues);
    }

    [Fact]
    public void AmbiguousSessionBlocks()
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "0"),
            extraResults: "<Race><Driver><Name>Other</Name><isPlayer>0</isPlayer><Laps>0</Laps></Driver></Race>");
        var facts = RealFactsTestData.Facts(xml, RealFactsTestData.Layout());

        Assert.Contains(RealFactsIssue.AmbiguousSession, facts.Issues);
        Assert.False(facts.IsReady);
    }

    [Fact]
    public void LapNumbersMustBeContiguousUniqueAndPositive()
    {
        var duplicate = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "0") + RealFactsTestData.Lap(1, "100"))),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.DuplicateLapNumber, duplicate.Issues);

        var nonContiguous = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "0") + RealFactsTestData.Lap(3, "100"))),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.NonContiguousLapNumbers, nonContiguous.Issues);

        var invalid = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1",
                laps: RealFactsTestData.Lap(0, "0"))),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.InvalidLapNumber, invalid.Issues);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("abc", false)]
    [InlineData("NaN", false)]
    [InlineData("Infinity", false)]
    [InlineData("-1", false)]
    public void MissingOrInvalidLapStartStaysNullAndBlocks(string? elapsed, bool expectMissing)
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "1",
                laps: RealFactsTestData.Lap(1, elapsed)));
        var facts = RealFactsTestData.Facts(xml, RealFactsTestData.Layout());

        Assert.Contains(expectMissing ? RealFactsIssue.MissingLapStart : RealFactsIssue.InvalidLapStart,
            facts.Issues);
        Assert.Null(Assert.Single(facts.Laps).StartElapsedTime);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void NonMonotonicOrDuplicateLapStartsBlock()
    {
        var nonMonotonic = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "100") + RealFactsTestData.Lap(2, "50"))),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.NonMonotonicLapStart, nonMonotonic.Issues);

        var duplicate = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(lapsField: "2",
                laps: RealFactsTestData.Lap(1, "100") + RealFactsTestData.Lap(2, "100"))),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.NonMonotonicLapStart, duplicate.Issues);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-1")]
    public void InvalidEventTimeBlocks(string? elapsed)
    {
        var xml = RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident(elapsed, "Player(0) reported contact (1) with Immovable")
                + "</Stream>");
        var facts = RealFactsTestData.Ready(xml);

        Assert.Contains(RealFactsIssue.InvalidEventTime, facts.Issues);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }

    [Fact]
    public void MissingStreamBlocksAndOutsideSafetyTagsAreStructural()
    {
        var noOutsideTags = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: "",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))),
            RealFactsTestData.Layout());
        AssertBlocked(noOutsideTags, RealFactsIssue.MissingStream);
        Assert.Empty(noOutsideTags.XEvents);

        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: "",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            extraSession: "<Incident et=\"10\">Player(0) reported contact (1) with Immovable</Incident>"),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.MissingStream);
        Assert.Contains(RealFactsIssue.UnsupportedEventStructure, facts.Issues);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void ExplicitEmptyStreamRepresentsZeroEvents()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            stream: "<Stream></Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.DoesNotContain(RealFactsIssue.MissingStream, facts.Issues);
        Assert.Equal("CCC", RealFactsTestData.Sequence(facts));
    }

    [Fact]
    public void DuplicateStreamBlocksWithoutReadingEvents()
    {
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: "<Stream><Incident et=\"10\">Player(0) reported contact (1) with Immovable</Incident></Stream><Stream></Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.DuplicateStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void KnownScoreAndSectorMetadataIsIgnored()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            stream: "<Stream><Score et=\"1\">1</Score><Sector et=\"2\">2</Sector></Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.DoesNotContain(RealFactsIssue.UnsupportedEventStructure, facts.Issues);
    }

    [Fact]
    public void UnknownDirectStreamChildBlocks()
    {
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: "<Stream><DriveThrough et=\"1\">No Further Action</DriveThrough></Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void KnownPenaltyMetadataIsInertAndDoesNotChangeSafetyFacts()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            stream: "<Stream><Penalty Driver=\"Player\" et=\"1\">"
                + "Player received Drive Thru penalty, 0s, 0laps for Speeding.</Penalty></Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.DoesNotContain(facts.SafetyRecords, record => record.Kind == SafetyRecordKind.X);
        Assert.DoesNotContain(RealFactsIssue.UnsupportedEventStructure, facts.Issues);
    }

    [Fact]
    public void NamespacedSafetyEventBlocksAndIsNotCounted()
    {
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream><fake:Incident xmlns:fake=\"urn:fake\" et=\"10\">"
                + "Player(0) reported contact (1) with Immovable</fake:Incident></Stream>"),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void NamespacedStreamBlocksAndIsNotRead()
    {
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<fake:Stream xmlns:fake=\"urn:fake\">"
                + "<Incident et=\"10\">Player(0) reported contact (1) with Immovable</Incident>"
                + "</fake:Stream>"),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void NestedSafetyEventsAreStructuralAndNotFlattened()
    {
        var nestedIncident = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream><Score><Incident et=\"10\">"
                + "Player(0) reported contact (1) with Immovable</Incident></Score></Stream>"),
            RealFactsTestData.Layout());
        AssertBlocked(nestedIncident, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(nestedIncident.XEvents);

        var nestedTrackLimit = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream><Score><TrackLimits et=\"10\" Driver=\"Player\">"
                + "No Further Action</TrackLimits></Score></Stream>"),
            RealFactsTestData.Layout());
        AssertBlocked(nestedTrackLimit, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(nestedTrackLimit.XEvents);

        var nestedInIncident = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream><Incident et=\"10\">Player(0) reported contact (1) with Immovable"
                + "<Incident et=\"11\">Player(0) reported contact (2) with Immovable</Incident>"
                + "</Incident></Stream>"),
            RealFactsTestData.Layout());
        AssertBlocked(nestedInIncident, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(nestedInIncident.XEvents);

        var unknownNested = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream><Score><Unexpected /></Score></Stream>"),
            RealFactsTestData.Layout());
        AssertBlocked(unknownNested, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(unknownNested.XEvents);
    }

    [Fact]
    public void SafetyTagsOutsideStreamAreStructuralAndNotRead()
    {
        var plain = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            extraSession: "<Incident et=\"10\">Player(0) reported contact (1) with Immovable</Incident>"),
            RealFactsTestData.Layout());
        AssertBlocked(plain, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(plain.XEvents);

        var namespaced = RealFactsTestData.Facts(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            extraSession: "<fake:Incident xmlns:fake=\"urn:fake\" et=\"10\">"
                + "Player(0) reported contact (1) with Immovable</fake:Incident>"),
            RealFactsTestData.Layout());
        AssertBlocked(namespaced, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(namespaced.XEvents);
    }

    [Fact]
    public void PlayerNameWithParenthesesIsAttributedByFullName()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(name: "Player (Test)",
                laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Player (Test)(0) reported contact (1) with Immovable")
                + "</Stream>"));

        Assert.True(facts.IsReady);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Contact, xEvent.Kind);
        Assert.Equal(2, xEvent.X);
    }

    [Fact]
    public void OtherDriverNameWithParenthesesIsIgnored()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("Player", "0") + RealFactsTestData.Other("Other (Test)", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Other (Test)(1) reported contact (1) with Immovable")
                + "</Stream>"));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void AmbiguousDriverNamePrefixIsUnattributed()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("A", "0") + RealFactsTestData.Other("A(1)", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "A(1)(2) reported contact (1) with Immovable")
                + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnattributedEvent);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Fact]
    public void PlayerPrefixIsNotConfusedWithOtherDriver()
    {
        var otherDriver = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("A B", "0") + RealFactsTestData.Other("A", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "A(1) reported contact (1) with Immovable")
                + "</Stream>"));
        Assert.True(otherDriver.IsReady);
        Assert.Empty(otherDriver.XEvents);

        var player = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("A B", "0") + RealFactsTestData.Other("A", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "A B(2) reported contact (1) with Immovable")
                + "</Stream>"));
        Assert.True(player.IsReady);
        Assert.Equal(2, Assert.Single(player.XEvents).X);
    }

    [Fact]
    public void NonNumericCarIdIsUnattributed()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10",
                    "Player(not-a-number) reported contact (1) with Immovable")
                + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnattributedEvent);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Fact]
    public void UnknownActionContainingContactSubstringIsNotContact()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10",
                    "Player(0) reported spin (1) with another vehicle reported contact")
                + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnknownIncidentKind);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.UnknownIncident, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Theory]
    [InlineData("reported contactX (1) with Immovable")]
    [InlineData("reported contacts (1) with Immovable")]
    [InlineData("reported contact-with (1) with Immovable")]
    public void ContactLookalikeActionIsUnknown(string action)
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", $"Player(0) {action}")
                + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnknownIncidentKind);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.UnknownIncident, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Fact]
    public void UnknownSessionKindMissingRootAndMissingResultsBlock()
    {
        var unknown = RealFactsTestData.Facts(RealFactsTestData.Document(
            sessionTag: "RaceX", drivers: RealFactsTestData.Player(lapsField: "0")),
            RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.UnknownSessionKind, unknown.Issues);

        var missingRoot = RealFactsTestData.Facts("<notLMU/>", RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.MissingRoot, missingRoot.Issues);

        var missingResults = RealFactsTestData.Facts("<rFactorXML/>", RealFactsTestData.Layout());
        Assert.Contains(RealFactsIssue.MissingResults, missingResults.Issues);
    }

    [Fact]
    public void NonWhitespaceStreamTextBlocks()
    {
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: "<Stream>not-an-event</Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void StreamCdataIsNotParsedAndBlocks()
    {
        const string cdata = "<![CDATA[<Incident et=\"10\">"
            + "Player(0) reported contact (1) with Immovable</Incident>]]>";
        var facts = RealFactsTestData.Facts(RealFactsTestData.Document(
            stream: $"<Stream>{cdata}</Stream>",
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))),
            RealFactsTestData.Layout());

        AssertBlocked(facts, RealFactsIssue.UnsupportedEventStructure);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void StreamWhitespaceCommentsAndKnownMetadataRemainCompatible()
    {
        var stream = "<Stream>\n  <Score et=\"1\">1</Score>\n  <!-- metadata -->\n"
            + "  <Sector et=\"2\">2</Sector>\n  <![CDATA[ \n  ]]>\n</Stream>";
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            stream: stream,
            drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0"))));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
        Assert.DoesNotContain(RealFactsIssue.UnsupportedEventStructure, facts.Issues);
        Assert.Equal("CCC", RealFactsTestData.Sequence(facts));
    }

    [Theory]
    [InlineData("Other(1)Unknown(7) reported contact (1) with Immovable")]
    [InlineData("Other(1) Unknown(7) reported contact (1) with Immovable")]
    public void UnknownFullNameWithKnownNumericPrefixIsUnattributed(string incidentText)
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("Player", "0") + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>" + RealFactsTestData.Incident("10", incidentText) + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnattributedEvent);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Fact]
    public void OtherDriverUnknownActionIsUnattributed()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("Player", "0") + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Other(1) reported spin (1) with Immovable")
                + "</Stream>"));

        AssertBlocked(facts, RealFactsIssue.UnattributedEvent);
        var xEvent = Assert.Single(facts.XEvents);
        Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
        Assert.Null(xEvent.X);
    }

    [Fact]
    public void ValidOtherDriverContactAfterIdIsIgnored()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player("Player", "0") + RealFactsTestData.Other("Other", "0"),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Other(1) reported contact (1) with Immovable")
                + "</Stream>"));

        Assert.True(facts.IsReady);
        Assert.Empty(facts.XEvents);
    }

    [Fact]
    public void KnownNameWithNumericParenthesesIsMatched()
    {
        var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
            drivers: RealFactsTestData.Player(name: "Player(1)",
                laps: RealFactsTestData.Lap(1, "0")),
            stream: "<Stream>"
                + RealFactsTestData.Incident("10", "Player(1)(0) reported contact (1) with Immovable")
                + "</Stream>"));

        Assert.True(facts.IsReady);
        Assert.Equal(2, Assert.Single(facts.XEvents).X);
    }

    [Fact]
    public void MissingEmptyOrMalformedCarIdIsUnattributed()
    {
        var texts = new[]
        {
            "Player reported contact (1) with Immovable",
            "Player() reported contact (1) with Immovable",
            "Player( reported contact (1) with Immovable"
        };

        foreach (var text in texts)
        {
            var facts = RealFactsTestData.Ready(RealFactsTestData.Document(
                drivers: RealFactsTestData.Player(laps: RealFactsTestData.Lap(1, "0")),
                stream: "<Stream>" + RealFactsTestData.Incident("10", text) + "</Stream>"));

            AssertBlocked(facts, RealFactsIssue.UnattributedEvent);
            var xEvent = Assert.Single(facts.XEvents);
            Assert.Equal(RealXKind.Unattributed, xEvent.Kind);
            Assert.Null(xEvent.X);
        }
    }

    private static void AssertBlocked(RealSessionFacts facts, RealFactsIssue issue)
    {
        Assert.Contains(issue, facts.Issues);
        Assert.False(facts.IsReady);
        Assert.Empty(facts.SafetyRecords);
    }
}
