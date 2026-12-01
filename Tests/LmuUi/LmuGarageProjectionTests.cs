using LMUPowerPack.App.Ui;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class LmuGarageProjectionTests
{
    [Theory]
    [InlineData(3260810, "2024 Pack 3", "2024 Pack 3 required")]
    [InlineData(3260820, "2024 Pack 4", "2024 Pack 4 required")]
    [InlineData(3511300, "2024 Pack 5", "2024 Pack 5 required")]
    [InlineData(0, "BASE GAME", "Base game · no DLC required")]
    public void Native_dlc_id_provides_pack_hint_independently_of_ownership(int appId, string label, string hint)
    {
        var assets = LmuAssets.ParseVehicles(System.Text.Json.Nodes.JsonNode.Parse(
            $$"""[{"id":"new-evo","desc":"Team","fullPathTree":"WEC 2026, GT3, Ferrari 296 LMGT3 Evo","isOwned":false,"dlcAppID":{{appId}}}]"""));
        var car = Assert.Single(LmuGarageProjection.Build(assets, null, "wec2026", "event"));
        Assert.False(car.Owned);
        Assert.Equal(label, car.ContentLabel);
        Assert.Equal(hint, car.UnavailableHint);
    }

    private static LmuAsset Car(string id, string model, bool owned, string season = "WEC 2025", string carClass = "GT3") =>
        new(id, id, [id, $"{season}, {carClass}, {model}", model], owned);

    [Fact]
    public void Native_models_include_unowned_and_new_models_without_a_static_mapping()
    {
        var models = LmuGarageProjection.Build([
            Car("m1", "Mercedes-AMG LMGT3", true),
            Car("m2", "Mercedes-AMG LMGT3", false),
            Car("new-evo", "Ferrari 296 LMGT3 Evo", false),
            Car("other-season", "Only in 2026", true, "WEC 2026"),
            Car("hyper", "A hypercar with GT3 in its name", true, carClass: "Hypercar")
        ], null, "wec2025", "mustang");

        Assert.Equal(2, models.Count);
        var owned = Assert.Single(models, model => model.Owned);
        Assert.Equal("Mercedes-AMG LMGT3", owned.Name);
        Assert.Equal(2, owned.Entries.Count);
        Assert.Equal("m1", owned.Selection!.Id);
        Assert.Equal("wec2025", owned.Season);
        var unowned = Assert.Single(models, model => !model.Owned);
        Assert.Equal("Ferrari 296 LMGT3 Evo", unowned.Name);
        Assert.Null(unowned.Selection);
    }

    [Fact]
    public void Current_livery_outside_event_season_is_not_selectable()
    {
        LmuAsset[] cars = [Car("event", "Mustang", true), Car("current", "Mustang", true, "WEC 2024")];
        var selected = Assert.Single(LmuGarageProjection.Build(cars, "current", "wec2025", "event"));
        Assert.Equal("event", selected.Selection!.Id);
        Assert.Equal("wec2025", selected.Season);
        Assert.DoesNotContain(selected.Entries, entry => entry.Id == "current");
        Assert.Equal("event", Assert.Single(LmuGarageProjection.Build(cars, null, "wec2025", "event")).Selection!.Id);
    }

    [Fact]
    public void Selection_refreshes_season_eligibility_and_resolves_native_livery()
    {
        LmuAsset[] cars = [Car("amg25", "Mercedes-AMG LMGT3", true),
            Car("ford25", "Ford Mustang LMGT3", true),
            Car("ford24", "Ford Mustang LMGT3", true, "WEC 2024"),
            Car("ford26", "Ford Mustang LMGT3", false, "WEC 2026")];
        Assert.Equal(2, LmuGarageProjection.BuildAll(cars, "amg25", "wec2024", "ford24").Count);
        Assert.Null(LmuGarageProjection.ResolveForSeason(cars, "amg25", "wec2024"));
        Assert.Equal("amg25", LmuGarageProjection.ResolveForSeason(cars, "amg25", "wec2025")?.Id);
        Assert.Equal("ford24", LmuGarageProjection.ResolveForSeason(cars, "ford25", "wec2024")?.Id);
        Assert.Null(LmuGarageProjection.ResolveForSeason(cars, "ford25", "wec2023"));
        Assert.Null(LmuGarageProjection.ResolveForSeason(cars, "ford25", "wec2026"));
        Assert.False(LmuGarageProjection.IsOwnedInSeason(cars, "ford25", "wec2024"));
        Assert.Null(LmuGarageProjection.ResolveForSeason([], "amg25", "wec2025"));
    }

    [Fact]
    public void Tour_accepts_owned_gt3_cars_from_multiple_native_seasons()
    {
        LmuAsset[] cars = [Car("ford25", "Ford Mustang LMGT3", true),
            Car("ford24", "Ford Mustang LMGT3", true, "WEC 2024"),
            Car("tour", "McLaren", true, "Logitech 2026")];
        Assert.Equal("ford24", LmuGarageProjection.ResolveForSeason(cars, "ford24", "lmutour2026")?.Id);
        Assert.True(LmuGarageProjection.IsOwnedInSeason(cars, "tour", "lmutour2026"));
        Assert.False(LmuGarageProjection.IsOwnedInSeason(cars, "tour", "wec2025"));
    }

    [Fact]
    public void Other_seasons_are_not_offered_for_the_event()
    {
        Assert.Empty(LmuGarageProjection.Build(
            [Car("owned", "Future GT3", true, "Future Series")], null, "wec2025", "event"));
    }
}
