using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuRaceResultMapperTests
{
    private static LmuResultDocument RaceDocument() =>
        LmuResultParser.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml")));

    private static LmuSessionResult Race() => LmuRaceResultMapper.ToSessionResult(RaceDocument());

    [Fact]
    public void SettlesOnClassPositionNotOverallPosition() =>
        // Seventh overall, first in GT3 — settling on Position would record a class win as P7.
        Assert.Equal(1, Race().FinishPosition);

    [Fact]
    public void CountsOnlyThePlayersIncidents() =>
        Assert.Equal(8, Race().IncidentCount);

    [Fact]
    public void ReadsFinishStatus() =>
        Assert.False(Race().DidNotFinish);

    [Fact]
    public void DropsUntimedLapsButKeepsTheirElapsedWindow()
    {
        var laps = Race().Laps;

        // Five laps driven, but lap 1 is the out-lap and has no time to report.
        Assert.Equal(4, laps.Count);
        Assert.Equal(TimeSpan.FromSeconds(133.6992), laps[0].LapTime);
    }

    [Fact]
    public void MarksLapsDirtyByElapsedTimeWindow()
    {
        // Lap@et is where the lap *started*; the player's on-track incidents land inside the
        // untimed out-lap window, so no timed lap is dirtied here. Reading et as the lap's end
        // put those same incidents in lap 2's window — the off-by-one this pins.
        Assert.All(Race().Laps, lap => Assert.True(lap.IsClean));
    }

    /// <summary>
    /// The game numbers track-limit rulings itself. It is not what the mapper maps by, which makes
    /// it exactly the independent check that the elapsed-time window is right.
    /// </summary>
    [Theory]
    [InlineData("race-multiclass.xml")]
    [InlineData("race-track-limits.xml")]
    public void ElapsedTimeWindowsAgreeWithTheGamesOwnLapNumbering(string fixture)
    {
        var xml = XDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", fixture)));
        var player = LmuResultParser.Parse(xml).Player!;

        var rulings = xml.Descendants("TrackLimits")
            .Where(t => (string?)t.Attribute("Driver") == player.Name)
            .Select(t => (
                ElapsedTime: double.Parse((string)t.Attribute("et")!),
                GameLap: int.Parse((string)t.Attribute("Lap")!)))
            .ToList();

        Assert.NotEmpty(rulings);

        foreach (var (elapsedTime, gameLap) in rulings)
        {
            // Lap@num counts from 1 and includes the out-lap; TrackLimits@Lap counts the same laps
            // from 0. A constant offset, not the track-dependent one the mapper used to assume.
            var ours = player.Laps.Last(lap => lap.ElapsedTime <= elapsedTime);
            Assert.Equal(gameLap, ours.Number - 1);
        }
    }

    [Fact]
    public void WavedThroughTrackLimitsLeavesTheLapClean()
    {
        var player = RaceDocument().Player!;
        Assert.Contains(player.TrackLimits,
            t => t is { Resolution: "No Further Action", ElapsedTime: >= 483.50 and < 614.25 });

        Assert.True(Race().Laps[2].IsClean);
        Assert.True(LmuRaceResultMapper.ToSessionResult(WithSingleTrackLimit("No Further Action"))
            .Laps.Single().IsClean);
    }

    [Fact]
    public void ActionedTrackLimitsDirtyTheLap()
    {
        Assert.False(LmuRaceResultMapper.ToSessionResult(WithSingleTrackLimit("Warning"))
            .Laps.Single().IsClean);
        Assert.False(LmuRaceResultMapper.ToSessionResult(WithSingleTrackLimit("Invalid Lap Cut Track"))
            .Laps.Single().IsClean);
    }

    [Fact]
    public void ATrackLimitsRulingUsuallyArrivesOnAnAlreadyInvalidatedLap()
    {
        var document = LmuResultParser.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-track-limits.xml")));
        var player = document.Player!;

        Assert.Equal(33, player.TrackLimits.Count);
        Assert.Contains(player.TrackLimits, t => t.Resolution == "Warning");
        Assert.Contains(player.TrackLimits, t => t.Resolution == "No Further Action");

        Assert.Equal(3, player.Laps.Count);
        Assert.All(player.Laps, lap => Assert.Null(lap.LapTime));

        // Which is why the career sees no laps at all rather than three dirty ones.
        Assert.Empty(LmuRaceResultMapper.ToSessionResult(document).Laps);
    }

    [Fact]
    public void RefusesFilesWithoutAPlayerEntry()
    {
        var noPlayer = RaceDocument() with { Player = null };
        Assert.Throws<InvalidOperationException>(() => LmuRaceResultMapper.ToSessionResult(noPlayer));
    }

    private static LmuResultDocument WithSingleTrackLimit(string resolution) =>
        new(
            Timestamp: new DateTime(2026, 1, 1),
            TrackVenue: "Venue",
            TrackEvent: "Event",
            GameVersion: "1.4000",
            SessionTag: "Race",
            SessionKind: SessionKind.Race,
            Minutes: 10,
            Player: new LmuDriver(
                Name: "Driver",
                VehName: "Veh",
                VehFile: "Veh.VEH",
                CarClass: "GT3",
                CarType: "Car",
                Position: 1,
                ClassPosition: 1,
                GridPos: 1,
                ClassGridPos: 1,
                FinishStatus: "Finished Normally",
                LapsCompleted: 1,
                Pitstops: 0,
                BestLapTime: TimeSpan.FromSeconds(90),
                Laps: [new LmuLap(1, 90, TimeSpan.FromSeconds(90))],
                Incidents: [],
                TrackLimits: [new LmuTrackLimit(120, "Driver", resolution)]));
}
