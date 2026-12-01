using System.Text.Json;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuGridPreviewCatalogTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "LMUPowerPack.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void OfflineLookupIgnoresClassOrderButDoesNotMixSeasonTrackOrMode()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "previews.json");
        var entry = new LmuGridPreviewEntry("wec2025", "monza", "MONZAWEC", "Monza", ["Hyper", "GT3"],
            LmuGridMode.SeasonPreset, 30, new() { ["Hyper"] = 12, ["GT3"] = 18 });
        File.WriteAllText(path, JsonSerializer.Serialize(new LmuGridPreviewDocument(1, DateTimeOffset.UtcNow, "test", [entry], []), LmuGridPreviewCatalog.JsonOptions));
        var catalog = new LmuGridPreviewCatalog(path);
        Assert.Equal(30, catalog.Find("wec2025", "monza", ["GT3", "Hyper"], LmuGridMode.SeasonPreset).OpponentCount);
        Assert.Null(catalog.Find("wec2024", "monza", ["GT3", "Hyper"], LmuGridMode.SeasonPreset).OpponentCount);
        Assert.Null(catalog.Find("wec2025", "monza-other-layout", ["GT3", "Hyper"], LmuGridMode.SeasonPreset).OpponentCount);
        Assert.Null(catalog.Find("wec2025", "monza", ["GT3", "Hyper"], LmuGridMode.FullGrid).OpponentCount);
        Assert.Null(catalog.Find("wec2025", "monza", ["GT3"], LmuGridMode.SeasonPreset).OpponentCount);
    }

    [Fact]
    public void MissingOrBrokenConfigurationDoesNotInventAnOpponentCount()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "missing.json");
        var missing = new LmuGridPreviewCatalog(path);
        Assert.Null(missing.Find("wec2025", "monza", ["GT3"], LmuGridMode.SeasonPreset).OpponentCount);
        File.WriteAllText(path, "invalid json");
        var broken = new LmuGridPreviewCatalog(path);
        Assert.NotNull(broken.LoadError);
        Assert.Null(broken.Find("wec2025", "monza", ["GT3"], LmuGridMode.SeasonPreset).OpponentCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
