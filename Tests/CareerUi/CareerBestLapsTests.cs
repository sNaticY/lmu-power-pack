using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class CareerBestLapsTests
{
    [Fact]
    public void Groups_by_track_and_layout_keeps_each_car_and_selects_fastest()
    {
        CareerBestLapView Lap(string layout, string car, double seconds) => new(
            "track", layout, "Monza", car, car, TimeSpan.FromSeconds(seconds),
            SessionKind.Race, new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc));
        var tracks = CareerBestLaps.Group([
            Lap("gp", "BMW", 110), Lap("gp", "Ferrari", 109.123),
            Lap("gp", "BMW", 112), Lap("short", "BMW", 70), Lap("gp", "Untimed", 0)]);

        Assert.Equal(2, tracks.Count);
        var gp = Assert.Single(tracks, track => track.LayoutKey == "gp");
        Assert.Equal("Ferrari", gp.Fastest.CarName);
        Assert.Equal(2, gp.Cars.Count);
        Assert.Equal(TimeSpan.FromSeconds(110), gp.Cars.Single(car => car.CarName == "BMW").LapTime);
        Assert.Equal("1:49.123", CareerBestLaps.Format(gp.Fastest.LapTime));
        Assert.Empty(CareerBestLaps.Build(null));
    }
}
