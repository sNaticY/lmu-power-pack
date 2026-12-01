#nullable enable

using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class Gt3CatalogTests
{
    [Fact]
    public void Catalog_contains_exact_official_ten_models()
    {
        var expected = new[]
        {
            Gt3Catalog.FordMustang, Gt3Catalog.MercedesAmg, Gt3Catalog.McLaren720s,
            Gt3Catalog.BmwM4, Gt3Catalog.Ferrari296, Gt3Catalog.CorvetteZ06,
            Gt3Catalog.AstonVantage, Gt3Catalog.Porsche911,
            Gt3Catalog.LexusRcF, Gt3Catalog.LamborghiniHuracan
        }.ToHashSet();
        var actual = Gt3Catalog.Cars.Select(c => c.Id).ToHashSet();

        Assert.Equal(10, actual.Count);
        Assert.True(expected.SetEquals(actual));
    }

    [Fact]
    public void Catalog_ids_are_unique()
    {
        Assert.Equal(Gt3Catalog.Cars.Count, Gt3Catalog.Cars.Select(c => c.Id.Value).Distinct().Count());
    }

    [Fact]
    public void Base_cars_are_exactly_ford_mercedes_mclaren()
    {
        var baseIds = Gt3Catalog.BaseCars.Select(c => c.Id).ToHashSet();

        Assert.Equal(3, baseIds.Count);
        Assert.Contains(Gt3Catalog.FordMustang, baseIds);
        Assert.Contains(Gt3Catalog.MercedesAmg, baseIds);
        Assert.Contains(Gt3Catalog.McLaren720s, baseIds);

        Assert.All(Gt3Catalog.BaseCars, c => Assert.Null(c.SteamAppId));
        Assert.All(Gt3Catalog.BaseCars, c => Assert.Null(c.PackName));
    }

    [Fact]
    public void Pack3_cars_map_to_steam_3260810()
    {
        var expected = new[] { Gt3Catalog.BmwM4, Gt3Catalog.Ferrari296, Gt3Catalog.CorvetteZ06 }.ToHashSet();
        var pack3 = Gt3Catalog.Cars.Where(c => c.Source == Gt3CarSource.Pack3).ToList();

        Assert.Equal(3, pack3.Count);
        Assert.True(expected.SetEquals(pack3.Select(c => c.Id).ToHashSet()));
        Assert.All(pack3, c => Assert.Equal(Gt3Catalog.Pack3SteamAppId, c.SteamAppId));
        Assert.All(pack3, c => Assert.Equal(Gt3Catalog.Pack3Name, c.PackName));
    }

    [Fact]
    public void Pack4_cars_map_to_steam_3260820()
    {
        var expected = new[] { Gt3Catalog.AstonVantage, Gt3Catalog.Porsche911 }.ToHashSet();
        var pack4 = Gt3Catalog.Cars.Where(c => c.Source == Gt3CarSource.Pack4).ToList();

        Assert.Equal(2, pack4.Count);
        Assert.True(expected.SetEquals(pack4.Select(c => c.Id).ToHashSet()));
        Assert.All(pack4, c => Assert.Equal(Gt3Catalog.Pack4SteamAppId, c.SteamAppId));
        Assert.All(pack4, c => Assert.Equal(Gt3Catalog.Pack4Name, c.PackName));
    }

    [Fact]
    public void Pack5_cars_map_to_steam_3511300()
    {
        var expected = new[] { Gt3Catalog.LexusRcF, Gt3Catalog.LamborghiniHuracan }.ToHashSet();
        var pack5 = Gt3Catalog.Cars.Where(c => c.Source == Gt3CarSource.Pack5).ToList();

        Assert.Equal(2, pack5.Count);
        Assert.True(expected.SetEquals(pack5.Select(c => c.Id).ToHashSet()));
        Assert.All(pack5, c => Assert.Equal(Gt3Catalog.Pack5SteamAppId, c.SteamAppId));
        Assert.All(pack5, c => Assert.Equal(Gt3Catalog.Pack5Name, c.PackName));
    }

    [Fact]
    public void Season_pass_membership_is_exactly_the_non_base_cars()
    {
        foreach (var c in Gt3Catalog.Cars)
            Assert.Equal(!c.IsBase, c.IsInSeasonPass);

        Assert.Equal(7, Gt3Catalog.Cars.Count(c => c.IsInSeasonPass));
    }

    [Fact]
    public void Bmw_m4_is_a_single_model_with_evo_variant_not_a_separate_id()
    {
        var m4 = Gt3Catalog.TryGet(Gt3Catalog.BmwM4);
        Assert.NotNull(m4);
        Assert.Contains("Evo", m4!.Variants);
        Assert.Equal(Gt3CarSource.Pack3, m4.Source);

        // Exactly one catalog entry is the M4 model; the Evo is not a second entry.
        var m4Entries = Gt3Catalog.Cars.Where(c => c.Id.Value.Contains("bmw-m4")).ToList();
        Assert.Single(m4Entries);
    }

    [Fact]
    public void TryGet_returns_null_for_unknown_id_and_IsKnown_is_false()
    {
        var unknown = new Gt3CarId("not-a-real-car");
        Assert.Null(Gt3Catalog.TryGet(unknown));
        Assert.False(Gt3Catalog.IsKnown(unknown));
    }
}
