using LMUPowerPack.App.Ui;
using LMUPowerPack.Domain;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests;

public class OfflineMapPreviewTests
{
    [Fact]
    public void Initial_map_contains_all_requested_states_and_a_separate_available_node()
    {
        var nodes = MapProjection.Project(SyntheticFixture.BuildCatalog(), OfflineMapPreview.Create());
        Assert.Equal("is-completed", Appearance(SyntheticFixture.Rookie));
        Assert.Equal("is-completed", Appearance(SyntheticFixture.Mid));
        Assert.Equal("is-available", Appearance(OfflineMapPreview.InitialSelection));
        Assert.Equal("is-available", Appearance(SyntheticFixture.Merge));
        Assert.NotEqual(SyntheticFixture.Merge, OfflineMapPreview.InitialSelection);
        Assert.Equal("is-dlc-missing", Appearance(SyntheticFixture.DlcSprint));
        Assert.Equal("is-rules-locked", Appearance(SyntheticFixture.Championship));
        Assert.Equal("is-rules-locked", Appearance(SyntheticFixture.StarGate));

        string Appearance(EventId id) => NodeAppearance.For(nodes.Single(n => n.Event.Id == id)).CssClass;
    }

    [Fact]
    public void Simulation_does_not_change_real_draft_defaults()
    {
        var draft = CareerState.CreateDraft(new CareerId("saved-draft"), LicenseGrade.R);
        var preview = OfflineMapPreview.Create();
        Assert.NotEqual(draft.Id, preview.Id);
        Assert.False(draft.OwnershipConfirmed);
        Assert.Empty(draft.ClaimedGoals);
        Assert.Empty(draft.Results);
        Assert.Equal(2, SyntheticFixture.BuildCatalog().GlobalStars(preview.ClaimedGoals));
        Assert.DoesNotContain(MapProjection.Project(SyntheticFixture.BuildCatalog(), preview),
            n => n.LockReasons.Contains(LockReason.Unconfirmed));
    }
}
