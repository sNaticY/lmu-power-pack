using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class SyntheticFixtureTests
{
    [Fact]
    public void Fixture_is_clearly_labelled_synthetic()
    {
        Assert.Contains("SYNTHETIC", SyntheticFixture.FixtureLabel);
    }

    [Fact]
    public void Catalog_is_consistent()
    {
        var catalog = SyntheticFixture.BuildCatalog();
        Assert.Equal(7, catalog.Events.Count);

        foreach (var ev in catalog.Events)
        {
            if (ev.Type == EventType.Single)
                Assert.Single(ev.Stages);
            else
                Assert.True(ev.Stages.Count > 1);
        }
    }

    [Fact]
    public void Free_ownership_has_no_dlc_and_dlc_ownership_does()
    {
        Assert.Empty(SyntheticFixture.FreeOwnership.Dlc);
        Assert.Contains("2024-pack-1", SyntheticFixture.DlcOwnership.Dlc);
        Assert.Contains("imola", SyntheticFixture.DlcOwnership.Tracks);
        Assert.DoesNotContain("imola", SyntheticFixture.FreeOwnership.Tracks);
    }

    [Fact]
    public void Fixture_contains_no_terminal_or_final_chapter_event()
    {
        foreach (var ev in SyntheticFixture.BuildEvents())
        {
            Assert.DoesNotContain("final", ev.Title, System.StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("terminal", ev.Title, System.StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("final", ev.Id.Value, System.StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("terminal", ev.Id.Value, System.StringComparison.OrdinalIgnoreCase);
        }
    }
}
