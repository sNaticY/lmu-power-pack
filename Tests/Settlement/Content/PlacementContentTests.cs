using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Content;

public sealed class PlacementContentTests
{
    [Fact]
    public void Shipped_placement_content_is_loadable_and_fifteen_minute_qualifying()
    {
        var placement = PlacementContent.Load();

        Assert.True(placement.IsReady, placement.Error);
        var content = Assert.IsType<EventContent>(placement.Content);
        Assert.Equal("wec2025", content.Execution.Season);
        Assert.Equal("6c01c2bba8c97798950b12756de021f34bcf7ba9", content.Execution.TrackAssetId);
        var qualifying = Assert.Single(content.Execution.Sessions);
        Assert.Equal(SessionKind.Qualifying, qualifying.Kind);
        Assert.Equal(TimeSpan.FromMinutes(15), qualifying.Length);
        Assert.NotNull(placement.TrackInstall);
    }

    [Fact]
    public void Shipped_track_install_catalog_has_the_reviewed_monza_layout()
    {
        var catalog = TrackInstallCatalog.Load();

        var monza = Assert.IsType<TrackInstallMapping>(
            catalog.Find("6c01c2bba8c97798950b12756de021f34bcf7ba9"));
        Assert.Equal("MONZAWEC", monza.SceneDesc);
        Assert.Equal("Monza_2023/1.31/layoutMonza.mas", monza.RelativeTrackData);
    }

    [Fact]
    public void Binder_uses_the_installed_track_and_event_identity()
    {
        var root = Path.Combine(Path.GetTempPath(), "opencode", "binder-" + Guid.NewGuid().ToString("N"));
        try
        {
            var install = Path.Combine(root, "Le Mans Ultimate");
            var trackDirectory = Path.Combine(install, "Installed", "Locations", "Monza_2023", "1.31");
            Directory.CreateDirectory(trackDirectory);
            File.WriteAllText(Path.Combine(trackDirectory, "layoutMonza.mas"), "fake");
            var profile = new DispatchProfile(
                DispatchProfile.Version,
                new(TestEventContent.TrackAssetId, TestEventContent.CarAssetId,
                    Path.Combine(trackDirectory, "layoutMonza.mas"), "OLD_SCENE",
                    TestEventContent.CarAssetId + ".VEH", "test"),
                Path.Combine(install, "UserData", "Saves"), "Player",
                [new(SessionKind.Qualifying, "OLD_SCENE", "Old car"), new(SessionKind.Race, "OLD_SCENE", "Old car")],
                ImmutableDictionary<string, LmuSessionPhase>.Empty);

            var bound = CareerDispatchBinder.Bind(profile, TestEventContent.Execution,
                new(TestEventContent.TrackAssetId, "MONZAWEC", "Monza_2023/1.31/layoutMonza.mas"));

            Assert.NotNull(bound);
            Assert.Equal(Path.Combine(trackDirectory, "layoutMonza.mas"), bound!.ReviewedMapping.TrackData);
            Assert.Equal("MONZAWEC", bound.ReviewedMapping.SceneDesc);
            Assert.All(bound.Sessions, session => Assert.Equal("MONZAWEC", session.ExpectedScene));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
