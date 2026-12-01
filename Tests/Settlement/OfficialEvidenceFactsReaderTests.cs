using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialEvidenceFactsReaderTests
{
    private const string Header = "2026/10/21 21:33:41";

    private static string Xml(string? header = Header, string? session = null, bool duplicateSession = false)
    {
        var headerElement = header is null ? "" : $"<TimeString>{header}</TimeString>";
        var sessionElement = session is null ? "" : $"<TimeString>{session}</TimeString>";
        if (duplicateSession && session is not null)
            sessionElement += $"<TimeString>{session}</TimeString>";
        return $"""
            <rFactorXML><RaceResults>{headerElement}<TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent>
            <GameVersion>1.4000</GameVersion><Race>{sessionElement}<Minutes>10</Minutes>
            <Driver><Name>Player</Name><isPlayer>1</isPlayer><VehFile>car-1.VEH</VehFile>
            <VehName>Car</VehName><CarClass>GT3</CarClass><Position>4</Position><ClassPosition>1</ClassPosition>
            <GridPos>8</GridPos><ClassGridPos>2</ClassGridPos><FinishStatus>Finished Normally</FinishStatus>
            <Laps>1</Laps></Driver></Race></RaceResults></rFactorXML>
            """;
    }

    private static OfficialObservedFacts Read(string xml) =>
        OfficialEvidenceFactsReader.Read(XDocument.Parse(xml));

    [Fact]
    public void Audit_weekend_header_and_three_session_times_remain_distinct_unspecified_observations()
    {
        var facts = new[] { "2026/10/21 21:33:59", "2026/10/21 21:40:06", "2026/10/21 21:46:00" }
            .Select(session => Read(Xml(session: session))).ToArray();
        Assert.All(facts, fact => Assert.Equal(new DateTime(2026, 10, 21, 21, 33, 41), fact.HeaderTimestamp));
        Assert.All(facts, fact => Assert.Equal(DateTimeKind.Unspecified, fact.SessionTimestamp!.Value.Kind));
        Assert.Equal(3, facts.Select(fact => fact.SessionTimestamp).Distinct().Count());
        Assert.Equal(new DateTime(2026, 10, 21, 21, 46, 0), facts[2].SessionTimestamp);
    }

    [Fact]
    public void Checked_in_race_fixture_exposes_distinct_header_and_session_times()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml");
        var facts = OfficialEvidenceFactsReader.Read(XDocument.Load(path));
        Assert.Equal(new DateTime(2025, 1, 22, 12, 0, 0), facts.HeaderTimestamp);
        Assert.Equal(new DateTime(2025, 1, 22, 12, 0, 20), facts.SessionTimestamp);
        Assert.Equal(DateTimeKind.Unspecified, facts.SessionTimestamp!.Value.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-timestamp")]
    public void Missing_or_invalid_session_timestamp_is_null_without_header_fallback(string? session)
    {
        var facts = Read(Xml(session: session));
        Assert.Equal(new DateTime(2026, 10, 21, 21, 33, 41), facts.HeaderTimestamp);
        Assert.Null(facts.SessionTimestamp);
    }

    [Fact]
    public void Duplicate_session_timestamp_is_rejected_like_other_duplicate_fields()
    {
        Assert.Throws<FormatException>(() => Read(Xml(session: "2026/10/21 21:46:00", duplicateSession: true)));
    }

    [Fact]
    public void Session_timestamp_does_not_fall_back_when_header_is_missing()
    {
        var facts = Read(Xml(header: null, session: "2026/10/21 21:46:00"));
        Assert.Null(facts.HeaderTimestamp);
        Assert.Equal(new DateTime(2026, 10, 21, 21, 46, 0), facts.SessionTimestamp);
        Assert.Equal(DateTimeKind.Unspecified, facts.SessionTimestamp!.Value.Kind);
    }

    [Fact]
    public void Null_session_timestamp_is_omitted_from_canonical_facts_payload()
    {
        var facts = new OfficialObservedFacts(SessionKind.Race, new DateTime(2026, 10, 21, 21, 33, 41),
            10, "Venue", "Event", "1.4000", "Player", "car-1.VEH", "GT3", 4, 1, 8, 2,
            "Finished Normally", 1);
        var json = System.Text.Json.JsonSerializer.Serialize(facts, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        });
        Assert.DoesNotContain("sessionTimestamp", json, StringComparison.OrdinalIgnoreCase);
    }
}
