using System.Collections.Immutable;
using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.RealFacts;

namespace LMUPowerPack.Tests.Settlement.RealFacts;

internal static class RealFactsTestData
{
    internal const string TrackData = @"C:\LMU\Installed\Locations\Test\layoutTest.mas";
    internal const string MonzaTrackData = @"C:\LMU\Installed\Locations\Monza\layoutMonza.mas";

    internal static TrackLayoutFacts Layout(string? trackData = TrackData, int turnCount = 3) =>
        new("test-layout", turnCount, "test-source", RealFactsVersions.ReaderVersion, trackData ?? "");

    internal static string Document(
        string sessionTag = "Race",
        string? trackData = TrackData,
        string drivers = "",
        string stream = "<Stream></Stream>",
        string extraSession = "",
        string extraResults = "")
    {
        var trackDataXml = trackData is null ? "" : $"<TrackData>{trackData}</TrackData>";
        return $"""
            <rFactorXML><RaceResults><TrackVenue>Test Venue</TrackVenue><TrackEvent>Test Event</TrackEvent>{trackDataXml}{extraResults}
            <{sessionTag}>{drivers}{stream}{extraSession}</{sessionTag}>
            </RaceResults></rFactorXML>
            """;
    }

    internal static string Player(
        string? name = "Player",
        string? lapsField = "1",
        string laps = "",
        string extra = "")
    {
        var nameXml = name is null ? "" : $"<Name>{name}</Name>";
        var lapsXml = lapsField is null ? "" : $"<Laps>{lapsField}</Laps>";
        return $"<Driver>{nameXml}<isPlayer>1</isPlayer>{lapsXml}{laps}{extra}</Driver>";
    }

    internal static string Other(string name = "Other", string? lapsField = "0") =>
        $"<Driver><Name>{name}</Name><isPlayer>0</isPlayer>"
        + (lapsField is null ? "" : $"<Laps>{lapsField}</Laps>")
        + "</Driver>";

    internal static string Lap(int? number, string? elapsed, string? lapTime = "50.0000")
    {
        var numberAttribute = number is null ? "" : $" num=\"{number}\"";
        var elapsedAttribute = elapsed is null ? "" : $" et=\"{elapsed}\"";
        return $"<Lap{numberAttribute}{elapsedAttribute}>{lapTime ?? ""}</Lap>";
    }

    internal static string Incident(string? elapsed, string text)
    {
        var attribute = elapsed is null ? "" : $" et=\"{elapsed}\"";
        return $"<Incident{attribute}>{text}</Incident>";
    }

    internal static string TrackLimit(
        string? elapsed,
        string? driver = "Player",
        string text = "No Further Action",
        string attributes = "")
    {
        var driverAttribute = driver is null ? "" : $" Driver=\"{driver}\"";
        var elapsedAttribute = elapsed is null ? "" : $" et=\"{elapsed}\"";
        return $"<TrackLimits{driverAttribute}{elapsedAttribute}{attributes}>{text}</TrackLimits>";
    }

    internal static RealSessionObservation Observation(string xml) =>
        RealSessionFactsReader.Read(XDocument.Parse(xml), "TEST-SHA256", 1234);

    internal static RealSessionFacts Facts(string xml, TrackLayoutFacts? layout = null) =>
        RealSessionFactsNormalizer.Normalize(Observation(xml), layout);

    internal static RealSessionFacts Ready(string xml, int turnCount = 3) =>
        Facts(xml, Layout(turnCount: turnCount));

    internal static string Sequence(RealSessionFacts facts) =>
        string.Concat(facts.SafetyRecords.Select(record =>
            record.Kind == SafetyRecordKind.Corner ? 'C' : 'X'));

    internal static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", name);

    internal static RealSessionObservation FixtureObservation(string name) =>
        RealSessionFactsReader.Read(File.ReadAllBytes(FixturePath(name)));

    internal static RealSessionFacts FixtureFacts(string name, int turnCount = 3)
    {
        var observation = FixtureObservation(name);
        var layout = new TrackLayoutFacts(
            "fixture-layout", turnCount, "test-source", RealFactsVersions.ReaderVersion,
            observation.TrackData ?? "missing-track-data");
        return RealSessionFactsNormalizer.Normalize(observation, layout);
    }
}
