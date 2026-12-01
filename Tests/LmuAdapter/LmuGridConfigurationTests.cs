using System.Text.Json.Nodes;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuGridConfigurationTests
{
    [Fact]
    public void UsesActualGridSizeAndGroupCountsNotSeasonConstants()
    {
        var single = LmuGridConfiguration.Parse(JsonNode.Parse("""{"grid":["a","b","c"],"GT3":3,"maxVehiclesAllowed":4}"""));
        var mixed = LmuGridConfiguration.Parse(JsonNode.Parse("""{"grid":["a","b","h"],"GT3":2,"Hyper":1,"maxVehiclesAllowed":4}"""));
        Assert.Equal(3, single.OpponentCount);
        Assert.Equal(3, single.Classes["GT3"]);
        Assert.Equal(2, mixed.Classes["GT3"]);
        Assert.Equal(1, mixed.Classes["Hyper"]);
        Assert.DoesNotContain("maxVehiclesAllowed", mixed.Classes.Keys);
        Assert.Null(LmuGridConfiguration.Parse(JsonNode.Parse("""{"grid":[]}""")).OpponentCount);
    }

    [Fact]
    public void SeasonFiltersUseNativeApiVocabulary()
    {
        Assert.Equal(new[] { "Hyper", "LMP2", "GT3" }, LmuSeasonContent.GridFiltersFor("wec2024"));
        Assert.Equal(new[] { "Hyper", "GTE" }, LmuSeasonContent.GridFiltersFor("wec2023"));
        Assert.Equal(new[] { "LMP2_ELMS", "LMP3", "GT3" }, LmuSeasonContent.GridFiltersFor("elms2026"));
    }
}
