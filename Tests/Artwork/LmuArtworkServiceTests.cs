using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Artwork;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.Artwork;

public sealed class LmuArtworkServiceTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "LMUPowerPack.Tests", Guid.NewGuid().ToString("N"));
    private const string Map = """[{"type":0,"x":0,"z":0},{"type":0,"x":10,"z":10},{"type":0,"x":0,"z":20},{"type":1,"x":2,"z":3}]""";

    [Fact]
    public async Task ImportsOnlyApprovedImagesAndReusesUnchangedFiles()
    {
        var install = Path.Combine(directory, "game");
        Directory.CreateDirectory(Path.Combine(install, "Bin"));
        using (var zip = ZipFile.Open(Path.Combine(install, "Bin", "UI.zip"), ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(@"start\images\tracks\logos\monzawec.svg").Open()))
                writer.Write("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><defs><path id=\"line\" d=\"M0 0L10 10\"/></defs><use xlink:href=\"#line\"/></svg>");
            using (var writer = new StreamWriter(zip.CreateEntry("start/images/cars/FrontThumbnail/car_frontAngle.webp").Open())) writer.Write("synthetic test image");
            zip.CreateEntry("start/images/manufacturer/example.svg");
            zip.CreateEntry("start/images/tracks/cards/monzawec.webp");
            zip.CreateEntry("start/assets/app.js");
            zip.CreateEntry("start/images/tracks/logos/../../escape.svg");
        }
        var service = NewService(new CountingHandler());
        Assert.False(service.HasCompletedImport);
        var first = await service.ImportAsync(install);
        Assert.True(NewService(new CountingHandler()).HasCompletedImport);
        var second = await service.ImportAsync(install);
        Assert.Equal(2, first.Imported);
        Assert.Equal(0, second.Imported);
        Assert.Equal(2, second.Unchanged);
        Assert.NotNull(service.TrackLogo(null, "Monza"));
        Assert.Contains("http://www.w3.org/1999/xlink", await File.ReadAllTextAsync(Path.Combine(service.DirectoryPath, "logos", "monzawec.svg")));
        Assert.NotNull(service.CarImage(new LmuAsset("car", "Car", [], true) { VehicleFile = @"C:\game\car.VEH" }));
        Assert.False(File.Exists(Path.Combine(service.DirectoryPath, "escape.svg")));
        Assert.False(Directory.Exists(Path.Combine(service.DirectoryPath, "manufacturers")));
        Assert.False(Directory.Exists(Path.Combine(service.DirectoryPath, "cards")));
        Assert.Null(LmuArtworkService.ImportRelativePath("/start/images/tracks/logos/a.svg"));
    }

    [Fact]
    public async Task PartialCacheOrInvalidManifestDoesNotCompleteOnboarding()
    {
        var service = NewService(new CountingHandler());
        var logos = Path.Combine(service.DirectoryPath, "logos");
        Directory.CreateDirectory(logos);
        await File.WriteAllTextAsync(Path.Combine(logos, "monzawec.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        Assert.False(service.HasCompletedImport);
        var manifest = Path.Combine(service.DirectoryPath, "manifest.json");
        await File.WriteAllTextAsync(manifest, "{interrupted");
        Assert.False(service.HasCompletedImport);
        await File.WriteAllTextAsync(manifest, """{"schemaVersion":"1","importedAt":"2026-11-19T12:00:00Z","entries":["logos/monzawec.svg"]}""");
        Assert.False(service.HasCompletedImport);
    }

    [Fact]
    public async Task UnnamespacedTrackLogoIsDisplayableAndLusailResolvesOffline()
    {
        var service = NewService(new CountingHandler());
        var logos = Path.Combine(service.DirectoryPath, "logos");
        Directory.CreateDirectory(logos);
        await File.WriteAllTextAsync(Path.Combine(logos, "interlagoswec.svg"), "<svg viewBox=\"0 0 10 10\"><path d=\"M0 0L10 10\"/></svg>");
        await File.WriteAllTextAsync(Path.Combine(logos, "qatarwec.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        var uri = Assert.IsType<string>(service.TrackLogo(null, "Interlagos"));
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]));
        Assert.Equal("http://www.w3.org/2000/svg", System.Xml.Linq.XDocument.Parse(xml).Root!.Name.NamespaceName);
        Assert.NotNull(service.TrackLogo(null, "Lusail"));
    }

    [Fact]
    public async Task ExistingSvgSurvivesServiceRestartAndNeverContactsGameAgain()
    {
        var handler = new CountingHandler();
        var service = NewService(handler);
        var first = await service.GetLayoutAsync("monza-main", true);
        Assert.NotNull(first.DataUri);
        Assert.True(File.Exists(service.LayoutPath("monza-main")));
        var restarted = NewService(handler);
        var cached = await restarted.GetLayoutAsync("monza-main", true);
        Assert.Equal(first.DataUri, cached.DataUri);
        var map = await restarted.GetLayoutAsync("monza-main", false, forMap: true);
        var mapUri = Assert.IsType<string>(map.DataUri);
        var mapSvg = Encoding.UTF8.GetString(Convert.FromBase64String(mapUri[(mapUri.IndexOf(',') + 1)..]));
        Assert.Contains("stroke-width=\"0.695\"", mapSvg);
        Assert.Equal(first.DataUri, (await restarted.GetLayoutAsync("monza-main", false)).DataUri);
        Assert.Equal(1, handler.Requests);
        Assert.Null((await restarted.GetLayoutAsync("monza-other-layout", false)).DataUri);
    }

    [Fact]
    public void SebringUsesTheGamesPresentationRotation()
    {
        var svg = LmuArtworkService.BuildLayoutSvg(JsonNode.Parse(Map), "SEBRINGWEC");
        // Raw (z,x) bounds have center (10,5). LMU rotates Sebring by 269.5 degrees.
        Assert.Contains("M5.087,15.043", svg);
        Assert.Equal(LmuArtworkService.BuildLayoutSvg(JsonNode.Parse(Map)),
            LmuArtworkService.BuildLayoutSvg(JsonNode.Parse(Map), "unknown-track"));
    }

    [Fact]
    public async Task LegacyUnrotatedCacheIsNotReused()
    {
        var handler = new CountingHandler();
        var service = NewService(handler);
        var legacy = service.LayoutPath("sebring-main").Replace("-v2.svg", ".svg");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, LmuArtworkService.BuildLayoutSvg(JsonNode.Parse(Map)));
        Assert.Null((await service.GetLayoutAsync("sebring-main", false)).DataUri);
        var result = await service.GetLayoutAsync("sebring-main", true, sceneDesc: "SEBRINGWEC");
        Assert.NotNull(result.DataUri);
        Assert.Contains("M5.087,15.043", await File.ReadAllTextAsync(service.LayoutPath("sebring-main")));
        Assert.True(File.Exists(legacy));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task UnavailableOrMalformedMapDoesNotCreateASuccessfulCache()
    {
        var handler = new CountingHandler { Body = "[]" };
        var service = NewService(handler);
        var result = await service.GetLayoutAsync("bad-layout", true);
        Assert.Null(result.DataUri);
        Assert.NotNull(result.Error);
        Assert.False(File.Exists(service.LayoutPath("bad-layout")));
        Assert.Throws<InvalidDataException>(() => LmuArtworkService.BuildLayoutSvg(JsonNode.Parse("""[{"type":0,"x":1,"z":2}]""")));
    }

    [Fact]
    public async Task ActiveSvgIsRejectedWithoutTouchingExistingCache()
    {
        var install = Path.Combine(directory, "game");
        Directory.CreateDirectory(Path.Combine(install, "Bin"));
        using (var zip = ZipFile.Open(Path.Combine(install, "Bin", "UI.zip"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("start/images/tracks/logos/monzawec.svg").Open()))
            writer.Write("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>bad()</script></svg>");
        var service = NewService(new CountingHandler());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportAsync(install));
        Assert.False(NewService(new CountingHandler()).HasCompletedImport);
        Assert.Null(service.TrackLogo(null, "Monza"));
    }

    private LmuArtworkService NewService(CountingHandler handler) => new(new LmuSettingsStore(directory),
        new LmuRestClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:6397") }));

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;
        public string Body = Map;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
