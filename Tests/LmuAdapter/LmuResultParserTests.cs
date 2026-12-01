using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

/// <summary>
/// Runs against unmodified result files captured from a real LMU install (copied read-only from
/// the ace-career test fixtures). A hand-written fixture only proves the parser agrees with our
/// belief about the format; these prove it agrees with the game's actual output.
/// </summary>
public sealed class LmuResultParserTests
{
    private static LmuResultDocument Load(string fileName) =>
        LmuResultParser.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", fileName)));

    private static LmuResultDocument Race() => Load("race-multiclass.xml");

    [Fact]
    public void ReadsHeaderFields()
    {
        var document = Race();

        Assert.Equal(new DateTime(2025, 1, 22, 12, 0, 0), document.Timestamp);
        Assert.Equal("Bahrain International Circuit", document.TrackVenue);
        Assert.Equal("8 Hours of Bahrain", document.TrackEvent);
        Assert.Equal("1.4000", document.GameVersion);
    }

    [Fact]
    public void IdentifiesSessionFromBlockTagNotFileName()
    {
        Assert.Equal("Race", Race().SessionTag);
        Assert.Equal(SessionKind.Race, Race().SessionKind);

        // File name says "88P1"; the block tag is what is actually consulted.
        Assert.Equal("Practice1", Load("practice.xml").SessionTag);
        Assert.Equal(SessionKind.Practice, Load("practice.xml").SessionKind);
    }

    [Fact]
    public void ReadsARealQualifyingSession()
    {
        // The game writes qualifying as bare <Qualify>, not <Qualify1>.
        var qualifying = Load("qualify-real.xml");

        Assert.Equal("Qualify", qualifying.SessionTag);
        Assert.Equal(SessionKind.Qualifying, qualifying.SessionKind);
        Assert.Equal(2, qualifying.Minutes);
        Assert.NotNull(qualifying.Player);
    }

    [Theory]
    [InlineData("Race", SessionKind.Race)]
    [InlineData("Practice1", SessionKind.Practice)]
    [InlineData("Practice2", SessionKind.Practice)]
    [InlineData("Qualify1", SessionKind.Qualifying)]
    [InlineData("Warmup", SessionKind.Practice)]
    public void MapsKnownSessionTags(string tag, SessionKind expected) =>
        Assert.Equal(expected, LmuResultParser.MapSessionKind(tag));

    [Fact]
    public void ReportsUnknownSessionTagAsNullRatherThanGuessing() =>
        Assert.Null(LmuResultParser.MapSessionKind("SomethingNew"));

    [Fact]
    public void PicksThePlayerOutOfTheField()
    {
        var player = Race().Player;

        Assert.NotNull(player);
        Assert.Equal("Sample Driver", player.Name);
        Assert.Equal("GT3", player.CarClass);
        Assert.Equal("Mercedes-AMG LMGT3", player.CarType);
        Assert.Equal("Finished Normally", player.FinishStatus);
    }

    [Fact]
    public void KeepsOverallAndClassPositionApart()
    {
        var player = Race().Player!;

        // Seventh overall, but a class win — exactly why settlement uses ClassPosition.
        Assert.Equal(7, player.Position);
        Assert.Equal(1, player.ClassPosition);
        Assert.Equal(22, player.GridPos);
        Assert.Equal(12, player.ClassGridPos);
    }

    [Fact]
    public void FiltersIncidentStreamDownToThePlayer()
    {
        // The session block carries 66 incidents for the whole grid; 8 are the player's.
        Assert.Equal(8, Race().Player!.Incidents.Count);
        Assert.All(Race().Player!.Incidents, i => Assert.StartsWith("Sample Driver(", i.Text));
    }

    [Fact]
    public void ReadsLapsWithElapsedTimeAndDistinguishesUntimedLaps()
    {
        var laps = Race().Player!.Laps;

        Assert.Equal(5, laps.Count);
        Assert.Equal(1, laps[0].Number);
        Assert.Equal(67.8825, laps[0].ElapsedTime, precision: 3);
        // The out-lap reads "--.----" rather than a time.
        Assert.Null(laps[0].LapTime);
        Assert.Equal(TimeSpan.FromSeconds(133.6992), laps[1].LapTime);
    }

    [Fact]
    public void RejectsFilesThatAreNotResultFiles()
    {
        Assert.Throws<FormatException>(() => LmuResultParser.Parse("<rFactorXML></rFactorXML>"));
        // Well-formed shell, but no session block holding drivers.
        Assert.Throws<FormatException>(() =>
            LmuResultParser.Parse("<rFactorXML><RaceResults><TrackVenue>X</TrackVenue></RaceResults></rFactorXML>"));
    }
}
