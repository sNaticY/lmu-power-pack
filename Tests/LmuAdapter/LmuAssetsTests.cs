using System.Text.Json.Nodes;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

/// <summary>
/// Fixtures are trimmed captures of real <c>/rest/race/track</c>,
/// <c>/rest/sessions/getTracksInSeries</c> and <c>/rest/sessions/getAllVehicles</c> responses —
/// field names and their inconsistencies (<c>owned</c> vs <c>isOwned</c>, <c>name</c> vs
/// <c>eventName</c>) are exactly what these tests exist to pin down.
/// </summary>
public sealed class LmuAssetsTests
{
    private static JsonNode Load(string fileName) =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", fileName)))!;

    private static IReadOnlyList<LmuAsset> Tracks() => LmuAssets.ParseTracks(Load("rest-tracks.json"));

    private static IReadOnlyList<LmuAsset> TracksInSeries() => LmuAssets.ParseTracks(Load("rest-tracks-in-series.json"));

    private static IReadOnlyList<LmuAsset> Vehicles() => LmuAssets.ParseVehicles(Load("rest-vehicles.json"));

    [Fact]
    public void ReadsTrackOwnershipFromTheOwnedField()
    {
        var tracks = Tracks();

        Assert.Equal(5, tracks.Count);
        Assert.Equal(3, tracks.Count(track => track.Owned));
        Assert.Contains(tracks, track => track is { Name: "6 Hours of Monza", Owned: true });
        Assert.Contains(tracks, track => track is { Name: "4 Hours of Imola", Owned: false });
    }

    [Fact]
    public void ReadsInSeriesTrackOwnershipFromIsOwnedRatherThanOwned()
    {
        // getTracksInSeries spells ownership isOwned, /rest/race/track spells it owned. Reading
        // only the latter made every in-series track unowned, so Resolve matched nothing.
        var tracks = TracksInSeries();

        Assert.Equal(5, tracks.Count);
        Assert.Equal(4, tracks.Count(track => track.Owned));
        Assert.Contains(tracks, track => track is { SceneDesc: "SPAWEC", Owned: true });
        Assert.Contains(tracks, track => track is { SceneDesc: "COTAWEC_NATIONAL", Owned: false, DlcAppId: 3151390 });
    }

    [Fact]
    public void StaticTrackDlcMetadataAddsPackInformationWithoutChangingOwnership()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, """{"fe6639bbf9617593fb6961d15673e9f226d0c182":{"track":"Imola","dlc":"2024 Pack 1","dlcAppId":2973290}}""");
            var enriched = LmuCatalogService.ApplyTrackDlcMetadata(Tracks(), path);
            Assert.Contains(enriched, track => track is { Name: "6 Hours of Imola", Owned: false, DlcAppId: 2973290 });
            Assert.Contains(enriched, track => track is { Name: "6 Hours of Monza", Owned: true, DlcAppId: null });
            File.WriteAllText(path, "not json");
            var tracks = Tracks();
            Assert.Same(tracks, LmuCatalogService.ApplyTrackDlcMetadata(tracks, path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadsInSeriesTrackNamesFromEventNameRatherThanName()
    {
        var spa = TracksInSeries().Single(track => track.SceneDesc == "SPAWEC");

        Assert.Equal("6 Hours of Spa-Francorchamps", spa.Name);
        Assert.Contains("Circuit de Spa-Francorchamps", spa.Names);
    }

    [Fact]
    public void ResolvesAnInSeriesTrackTheWayTheLaunchChainDoes()
    {
        Assert.Equal("SPAWEC", LmuAssets.Resolve(TracksInSeries(), "654b82c70186b3a6f0c442c0ca3465cda3acacd9")?.SceneDesc);
        Assert.Equal("SPAWEC", LmuAssets.Resolve(TracksInSeries(), "SPAWEC")?.SceneDesc);
        Assert.Equal("MONZAWEC", LmuAssets.Resolve(TracksInSeries(), "Autodromo Nazionale Monza")?.SceneDesc);
    }

    [Fact]
    public void ReadsVehicleOwnershipFromTheDifferentlyNamedIsOwnedField()
    {
        var vehicles = Vehicles();

        Assert.Equal(3, vehicles.Count(vehicle => vehicle.Owned));
        Assert.Contains(vehicles, vehicle => vehicle is { Id: "311_ACTIONDD216F75", Owned: true });
    }

    [Fact]
    public void KeepsTheVehFileStyleIdThatSetCurrentVehicleRequires() =>
        // Not the 40-char hash /rest/race/car hands out, which that endpoint rejects.
        Assert.All(Vehicles(), vehicle => Assert.DoesNotContain('-', vehicle.Id));

    [Fact]
    public void TracksUseFortyCharacterHexIds() =>
        Assert.All(Tracks(), track => Assert.Equal(40, track.Id.Length));

    [Fact]
    public void ResolvesByExactId() =>
        Assert.Equal("6 Hours of Monza", LmuAssets.Resolve(Tracks(), "9ba9f88073a6770f399aee7ac9ed4281e8b9e166")?.Name);

    [Fact]
    public void ResolvesByExactName() =>
        Assert.Equal("311_ACTIONDD216F75", LmuAssets.Resolve(Vehicles(), "Action Express Racing #311:LM")?.Id);

    [Fact]
    public void FallsBackToContainmentForHandAuthoredSlugs()
    {
        Assert.Equal("6 Hours of Monza", LmuAssets.Resolve(Tracks(), "Monza")?.Name);
        Assert.Equal("311_ACTIONDD216F75", LmuAssets.Resolve(Vehicles(), "Action Express")?.Id);
    }

    [Fact]
    public void NeverResolvesToUnownedContent()
    {
        // Unowned content is selectable through the API and then breaks the rest of the flow,
        // so it must not be reachable even on an otherwise exact match.
        Assert.Null(LmuAssets.Resolve(Tracks(), "4 Hours of Imola"));
        Assert.Null(LmuAssets.Resolve(Vehicles(), "51_25_AFCODD49435F"));
    }

    [Fact]
    public void ResolvesACarByItsModelName() =>
        Assert.Equal("46_25_ADES51981969", LmuAssets.Resolve(Vehicles(), "ADESS AD25 LMP3")?.Id);

    [Fact]
    public void PrefersAnExactModelOverALongerModelThatContainsIt()
    {
        // "Aston Martin Vantage AMR" is a prefix of "Aston Martin Vantage AMR LMGT3"; containment
        // alone resolves the GTE car to the GT3 one.
        var vehicles = LmuAssets.ParseVehicles(JsonNode.Parse("""
            [
              {"id":"gt3","desc":"Team #1:LM","fullPathTree":"WEC 2024, LMGT3, Aston Martin Vantage AMR LMGT3","isOwned":true},
              {"id":"gte","desc":"Team #2:LM","fullPathTree":"WEC 2023, LMGTE, Aston Martin Vantage AMR","isOwned":true}
            ]
            """));

        Assert.Equal("gte", LmuAssets.Resolve(vehicles, "Aston Martin Vantage AMR")?.Id);
        Assert.Equal("gt3", LmuAssets.Resolve(vehicles, "Aston Martin Vantage AMR LMGT3")?.Id);
    }

    [Fact]
    public void ReturnsNullForAnUnknownAsset() =>
        Assert.Null(LmuAssets.Resolve(Tracks(), "Nürburgring Nordschleife"));

    [Fact]
    public void ReturnsNullForAnEmptyQuery() =>
        Assert.Null(LmuAssets.Resolve(Tracks(), "  "));

    [Fact]
    public void SurvivesMalformedPayloads()
    {
        Assert.Empty(LmuAssets.ParseTracks(null));
        Assert.Empty(LmuAssets.ParseTracks(JsonNode.Parse("""{"error":"nope"}""")));
        // Entries carrying nulls where other entries carry strings must not take down the list.
        Assert.Empty(LmuAssets.ParseVehicles(JsonNode.Parse("""[{"id":null,"desc":null}]""")));
    }
}
