using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Tests.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Lmu.OfficialUi;

public sealed class LmuRestLoadingHandoffTests
{
    [Theory]
    [InlineData("", "/main-menu/home")]
    [InlineData("?cache=14200", "/main-menu/home/")]
    [InlineData("", "/main-menu/home?refresh=1")]
    public async Task ReturnsIdleMenuToHomeBeforePreparingWeekend(string query, string homeRoute)
    {
        var game = new Game { MenuRoute = "/main-menu/settings", DocumentQuery = query, HomeRoute = homeRoute };
        var prepared = await game.Handoff().PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        Assert.Equal(LmuOfficialUiPage.MainMenu, prepared.Page);
        Assert.Equal(1, game.HomeRequests);
        Assert.Equal(0, game.LoadCount);
    }

    [Fact]
    public async Task PendingContextIsRestoredBeforeReturningToHome()
    {
        var game = new Game { MenuRoute = "/main-menu/settings", PendingTransaction = true };
        await game.Handoff().PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        Assert.True(game.Restored);
        Assert.Equal(1, game.HomeRequests);
        Assert.Equal(0, game.LoadCount);
    }

    [Fact]
    public async Task GameDisconnectStopsLoadingObservationAndNeverResubmitsTheLoad()
    {
        var game = new Game();
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        await handoff.GenerateWeekendAsync(prepared, game.Preset, 95, (_, _) => { game.Persisted = true; return Task.CompletedTask; }, CancellationToken.None);
        var receipt = await handoff.BeginLoadAsync(prepared);
        game.Disconnected = true;
        var failure = await Assert.ThrowsAsync<LmuOfficialUiException>(() => handoff.WaitForMonitorAsync(receipt).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("disconnected", failure.Message);
        Assert.Equal(1, game.LoadCount);
    }

    [Fact]
    public async Task AnnouncesActualLoadingBeforeMonitorConfirmationAndOnlyOnce()
    {
        var game = new Game { LoadingPolls = 2 };
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        await handoff.GenerateWeekendAsync(prepared, game.Preset, 95, (_, _) => { game.Persisted = true; return Task.CompletedTask; }, CancellationToken.None);
        var notifications = 0;
        LmuOfficialUiLoadReceipt? observed = null;
        handoff.LoadingStarted += (_, receipt) =>
        {
            notifications++;
            observed = receipt;
            Assert.True(game.LoadingPolls > 0, "The event must arrive during loading, before the monitor.");
        };
        var load = await handoff.BeginLoadAsync(prepared);
        Assert.Equal(0, notifications);
        await handoff.WaitForMonitorAsync(load);
        Assert.Equal(1, notifications);
        Assert.Equal(load, observed);
        Assert.Equal(1, game.LoadCount);
    }

    [Fact]
    public void SavedPresetComparisonUsesCoreAssetsRatherThanRoundTripMetadata()
    {
        var live = JsonNode.Parse(LmuSaveTestData.InnerJson())!["SessionPreset"]!.DeepClone();
        var saved = live.DeepClone();
        saved["Player"]!["CUSTOMLIVERY"] = JsonNode.Parse("""{"paintBlobID":"","teamName":"","vehicleNumber":""}""");
        var original = saved.ToJsonString();
        live["Player"]!["Game Options"]!["AI Driver Strength"] = 95;
        live["Player"]!["Game Options"]!["Race Length"] = 0.01388889;
        live["Player"]!["SCENE"]!["Scene Description"] = " monzawec ";
        Assert.True(LmuRestLoadingHandoff.SavePresetMatches(live, saved));
        Assert.Equal(original, saved.ToJsonString());
        live["Player"]!["DRIVER"]!["Vehicle"] = "Wrong car";
        Assert.False(LmuRestLoadingHandoff.SavePresetMatches(live, saved));
        Assert.False(LmuRestLoadingHandoff.SavePresetMatches(null, saved));
    }

    [Theory]
    [InlineData(1234, true, false, false, true)]
    [InlineData(1234, true, true, false, false)]
    [InlineData(1234, true, false, true, true)]
    [InlineData(1234, false, false, true, false)]
    [InlineData(9999, false, false, false, true)]
    public async Task SavedLoadAcceptsNativePresetNormalizationButRequiresExactNativeIdentity(long monitorId, bool accepted,
        bool playerDriving, bool savedPitPaused, bool driveAvailable)
    {
        var game = new Game { Persisted = true, NormalizeSavedPreset = true, MonitorNativeId = monitorId,
            PlayerDriving = playerDriving, SavedPitPaused = savedPitPaused, DriveAvailable = driveAvailable };
        var source = JsonNode.Parse(LmuSaveTestData.InnerJson(uniqueSessionId: 1234))!.AsObject();
        source["coopGameID"] = "";
        source["playerVehicle"] = JsonNode.Parse("""{"drivers":[{"selectedAIStrength":95}]}""");
        source["SessionPreset"]!["Player"]!["CUSTOMLIVERY"] = JsonNode.Parse("""{"paintBlobID":"","teamName":"","vehicleNumber":""}""");
        var bytes = LmuSaveTestData.Envelope(source.ToJsonString());
        var path = Path.Combine(Path.GetTempPath(), "opencode", "saved-load-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var handoff = game.Handoff();
            var prepared = await handoff.PrepareSaveAsync(new("test", "BACKUP", "test", path,
                Convert.ToHexString(SHA256.HashData(bytes)), 1234, SessionKind.Race, "track", "car", null));
            var load = await handoff.BeginLoadAsync(prepared);
            if (accepted)
            {
                var proof = await handoff.WaitForMonitorAsync(load);
                Assert.Equal(1234, proof.NativeSave["uniqueSessionID"]!.GetValue<long>());
                Assert.Equal(playerDriving, proof.PlayerAlreadyDriving);
            }
            else if (savedPitPaused)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handoff.WaitForMonitorAsync(load, timeout.Token));
            }
            else
                await Assert.ThrowsAsync<LmuOfficialUiException>(() => handoff.WaitForMonitorAsync(load));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(0, game.GenerateCount);
            Assert.Equal(1, game.LoadCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PersistsTheOneGeneratedIdentityBeforeLoadingAndProvesTheMonitorWithoutPixels()
    {
        var game = new Game();
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        var id = await handoff.GenerateWeekendAsync(prepared, game.Preset, 95, (nativeId, _) =>
        {
            Assert.Equal(1234, nativeId);
            Assert.Equal(0, game.LoadCount);
            game.Persisted = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        var load = await handoff.BeginLoadAsync(prepared);
        var monitor = await handoff.WaitForMonitorAsync(load);
        Assert.Equal(1234, id);
        Assert.Equal(1, game.GenerateCount);
        Assert.Equal(1, game.LoadCount);
        Assert.Empty(monitor.FrameSha256);
        Assert.NotNull(monitor.ContextReceipt);
        Assert.Equal("quick-race", monitor.ContextReceipt.Context["eventMode"]!.GetValue<string>());
    }

    [Fact]
    public async Task FailedIdentityPersistenceCannotLoadOrGenerateAReplacementIdentity()
    {
        var game = new Game();
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => handoff.GenerateWeekendAsync(prepared, game.Preset, 95,
            (_, _) => throw new IOException("disk unavailable"), CancellationToken.None));
        await Assert.ThrowsAsync<LmuOfficialUiException>(() => handoff.BeginLoadAsync(prepared));
        await Assert.ThrowsAsync<LmuOfficialUiException>(() => handoff.GenerateWeekendAsync(prepared,
            game.Preset, 95, null, CancellationToken.None));
        Assert.Equal(1, game.GenerateCount);
        Assert.Equal(0, game.LoadCount);
        await handoff.AbortPreparationAsync(prepared);
        Assert.True(game.Restored);
    }

    [Theory]
    [InlineData(1234, true)]
    [InlineData(9999, false)]
    public async Task FreshWeekendContinuesWhenPlayerAlreadyDrivesOnlyForExactIdentity(long nativeId, bool matches)
    {
        var game = new Game { PlayerDriving = true, MonitorNativeId = nativeId };
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        await handoff.GenerateWeekendAsync(prepared, game.Preset, 95, (_, _) => { game.Persisted = true; return Task.CompletedTask; }, CancellationToken.None);
        var load = await handoff.BeginLoadAsync(prepared);
        if (matches)
            Assert.True((await handoff.WaitForMonitorAsync(load)).PlayerAlreadyDriving);
        else
            await Assert.ThrowsAsync<LmuOfficialUiException>(() => handoff.WaitForMonitorAsync(load));
        Assert.Equal(1, game.LoadCount);
    }

    [Fact]
    public async Task TransientIdentityFailureDoesNotFailAnOtherwiseLoadedWeekend()
    {
        var game = new Game { IdentityFailures = 1 };
        var handoff = game.Handoff();
        var prepared = await handoff.PrepareWeekendAsync(new("wec2024", "track", "car", SessionKind.Race), _ => Task.CompletedTask);
        await handoff.GenerateWeekendAsync(prepared, game.Preset, 95, (_, _) => { game.Persisted = true; return Task.CompletedTask; }, CancellationToken.None);
        var load = await handoff.BeginLoadAsync(prepared);
        Assert.Equal(1234, (await handoff.WaitForMonitorAsync(load)).NativeSave["uniqueSessionID"]!.GetValue<long>());
        Assert.Equal(1, game.LoadCount);
    }

    // One small local fake models only the REST/context boundary needed by the ownership check.
    // It is not native injection or real LMU acceptance evidence.
    private sealed class Game : HttpMessageHandler, ILmuGameContextBridge
    {
        internal JsonObject Preset = JsonNode.Parse("""{"Player":{"Game Options":{"Race Finish Criteria":2},"Race Conditions":{}},"Grid":["car"]}""")!.AsObject();
        internal int GenerateCount, LoadCount;
        internal int IdentityFailures, LoadingPolls;
        internal bool Persisted, Restored;
        internal bool PendingTransaction, Disconnected;
        internal bool NormalizeSavedPreset;
        internal string MenuRoute = "/main-menu/home";
        internal string HomeRoute = "/main-menu/home";
        internal string DocumentQuery = "";
        internal int HomeRequests;
        internal bool PlayerDriving;
        internal bool SavedPitPaused;
        internal bool DriveAvailable = true;
        internal long MonitorNativeId = 1234;
        private readonly DateTime _started = new(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
        internal LmuRestLoadingHandoff Handoff() => new(new LmuRestClient(new HttpClient(this)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), this, () => @"C:\LMU");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            JsonNode? body = null;
            var status = HttpStatusCode.OK;
            switch (path)
            {
                case "/navigation/state":
                    if (Disconnected) throw new HttpRequestException("The game exited.");
                    body = JsonNode.Parse(LoadCount == 0
                        ? """{"state":{"navigationState":"NAV_MAIN_MENU","gameState":"GSTATE_SETUP"},"loadingStatus":{"loading":false}}"""
                        : LoadingPolls-- > 0
                            ? """{"state":{"navigationState":"NAV_LOADING","gameState":"GSTATE_INIT"},"loadingStatus":{"loading":true}}"""
                        : PlayerDriving
                            ? """{"state":{"navigationState":"NAV_REALTIME","gameState":"GSTATE_DYN"},"loadingStatus":{"loading":false}}"""
                            : """{"state":{"navigationState":"NAV_EVENT","gameState":"GSTATE_DYN"},"loadingStatus":{"loading":false}}""");
                    break;
                case "/rest/garage/refreshsetups": break;
                case "/rest/garage/isrefreshinprogress": status = HttpStatusCode.NotFound; break;
                case "/rest/sessions/": body = JsonNode.Parse("""{"SESSSET_Num_Opponents":{"currentValue":0}}"""); break;
                case "/rest/sessions/opponents": body = new JsonArray(); break;
                case "/rest/options/settings": body = JsonNode.Parse("""{"GAMEOPT_ai_driverstrength":{"currentValue":95}}"""); break;
                case "/rest/sessions/SessionPresets/applyPreset":
                    Preset = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject(); break;
                case "/rest/sessions/SessionPresets/requestPreset":
                    body = Preset.DeepClone();
                    if (NormalizeSavedPreset) body["Player"]!.AsObject().Remove("CUSTOMLIVERY");
                    break;
                case "/rest/sessions/SaveLoad/generateSaveFileFromSessionPreset": GenerateCount++; body = Save(); break;
                case "/rest/sessions/SaveLoad/loadGame":
                    var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
                    if (payload?["patch"]?["aiStrength"] is { } ai)
                        Preset["Player"]!["Game Options"]!["AI Driver Strength"] = ai.DeepClone();
                    Assert.True(Persisted); LoadCount++; break;
                case "/rest/sessions/GetGameState":
                    body = JsonNode.Parse(PlayerDriving
                        ? """{"MultiStintState":"DRIVING","inMonitor":false,"playerVehicleLoaded":true}"""
                        : SavedPitPaused ? """{"MultiStintState":"PAUSED_AI_IN_PIT","inMonitor":false,"playerVehicleLoaded":true}"""
                        : """{"MultiStintState":"MONITOR_MENU","inMonitor":true,"playerVehicleLoaded":true}"""); break;
                case "/rest/sessions/SaveLoad/getSaveJSON":
                    if (IdentityFailures-- > 0) status = HttpStatusCode.ServiceUnavailable;
                    else body = Save();
                    break;
                default: throw new InvalidOperationException("Unexpected endpoint: " + path);
            }
            return new(status) { Content = new StringContent(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };
        }
        private JsonObject Save() => new() { ["uniqueSessionID"] = LoadCount > 0 ? MonitorNativeId : 1234, ["currentSession"] = 10,
            ["SessionPreset"] = Preset.DeepClone(),
            ["playerVehicle"] = JsonNode.Parse("""{"drivers":[{"selectedAIStrength":95}]}""") };
        public Task<LmuGameContextReceipt> ExecuteAsync(LmuContextCommand command, Guid owner, JsonObject? details = null, CancellationToken ct = default)
        {
            if (command == LmuContextCommand.Restore) { Restored = true; PendingTransaction = false; }
            if (command == LmuContextCommand.GoHome && PendingTransaction) throw new InvalidOperationException("Transaction is pending.");
            if (command == LmuContextCommand.GoHome) { HomeRequests++; MenuRoute = HomeRoute; }
            return Task.FromResult(new LmuGameContextReceipt(123, _started, 456, "test-only", new JsonObject
            {
                ["href"] = "http://127.0.0.1:6397/start/index.html" + DocumentQuery + "#"
                    + (LoadCount == 0 ? MenuRoute : SavedPitPaused ? "/event/menu/pit" : "/event/monitor"),
                ["homeRequested"] = command == LmuContextCommand.GoHome,
                ["restored"] = Restored,
                ["transactionPending"] = PendingTransaction,
                ["transactionOwner"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                ["eventMode"] = "quick-race", ["prepared"] = true, ["committed"] = true,
                ["serverDetails"] = details?.ToJsonString(), ["driveAvailable"] = LoadCount > 0 && !PlayerDriving && DriveAvailable
            }));
        }
    }
}
