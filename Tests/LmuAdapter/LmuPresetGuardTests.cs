using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

/// <summary>
/// Guards the launch chain's shape: the order the game insists on, the empty-body requestPreset,
/// and the circuit-breakers that stop it before <c>generateSaveFileFromSessionPreset</c> whenever
/// the state it would consume is not the one that was asked for. Uses a fake HttpMessageHandler so
/// no real LMU REST call is ever made.
/// </summary>
public sealed class LmuPresetGuardTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _responses;

        public ScriptedHandler(Dictionary<string, (HttpStatusCode, string)> responses) => _responses = responses;

        public List<string> Calls { get; } = new();

        public Func<string, List<string>, (HttpStatusCode Status, string Body)?>? Dynamic { get; set; }

        public List<(string Method, string Path, string? Body, string? ContentType)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(path);
            Requests.Add((request.Method.Method, path,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Content?.Headers.ContentType?.MediaType));

            HttpStatusCode status;
            string body;
            if (Dynamic?.Invoke(path, Calls) is { } scripted)
            {
                (status, body) = scripted;
            }
            else
            {
                var match = _responses.FirstOrDefault(entry => path.Contains(entry.Key, StringComparison.OrdinalIgnoreCase));
                (status, body) = match.Key is null ? (HttpStatusCode.OK, "{}") : match.Value;
            }

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private const string Season = "wec2025";

    private const string FullPreset =
        """{"Player":{"Game Options":{"Race Finish Criteria":0,"Race Time":30,"Race Laps":10},"Race Conditions":{"Formation Lap":0}},"Grid":[]}""";

    private const string OwnedTrack =
        """[{"id":"track-1","name":"6 Hours of Spa-Francorchamps","sceneDesc":"SPAWEC","owned":true}]""";
    private const string OwnedCar = """[{"id":"car-1","desc":"Iron Lynx #60","fullPathTree":"WEC 2025, GT3, Mercedes-AMG LMGT3","isOwned":true}]""";
    private const string Grid = """{"grid":[{"id":1},{"id":2}],"GT3":2}""";
    private const string AiOptions = """{"GAMEOPT_ai_driverstrength":{"currentValue":95,"minValue":75,"maxValue":105}}""";
    private const string NavState = """{"loadingStatus":{"loading":false,"track":{"track":"6 Hours of Spa-Francorchamps"},"loadingData":"{\"selectedCar\":{\"desc\":\"Iron Lynx #60\"}}"},"state":{"gameState":"GSTATE_SETUP"}}""";
    private const string LoadedNavState = """{"loadingStatus":{"loading":false,"track":{"track":"6 Hours of Spa-Francorchamps"},"loadingData":"{\"selectedCar\":{\"desc\":\"Iron Lynx #60\"}}"},"state":{"gameState":"GSTATE_DYN","gameSession":"RACE1"}}""";

    private static Dictionary<string, (HttpStatusCode, string)> BaseScript() => new()
    {
        ["setCurrentChampionshipTemplate"] = (HttpStatusCode.OK, "{}"),
        ["getCurrentChampTemplate"] = (HttpStatusCode.OK, $"\"{Season}\""),
        ["getDefaultPresetForTrack"] = (HttpStatusCode.OK, FullPreset),
        ["applyPreset"] = (HttpStatusCode.OK, "{}"),
        ["getTracksInSeries"] = (HttpStatusCode.OK, OwnedTrack),
        ["/rest/race/track"] = (HttpStatusCode.OK, "{}"),
        ["getAllAvailableVehicles"] = (HttpStatusCode.OK, OwnedCar),
        ["SetCurrentVehicle"] = (HttpStatusCode.OK, "{}"),
        ["Championship/getGrid"] = (HttpStatusCode.OK, Grid),
        ["/rest/options/long"] = (HttpStatusCode.OK, "{}"),
        ["/rest/options/settings"] = (HttpStatusCode.OK, AiOptions),
        ["refreshSetups"] = (HttpStatusCode.OK, "{}"),
        ["/rest/sessions/amount"] = (HttpStatusCode.OK, """{"PRACTICE":1,"QUALIFY":1,"RACE":1,"WARMUP":0}"""),
        ["/navigation/state"] = (HttpStatusCode.OK, NavState),
    };

    private static async Task<(LmuWeekendSetupReport Report, List<string> Calls, ScriptedHandler Handler)> RunChain(
        Dictionary<string, (HttpStatusCode, string)> script,
        LmuWeekendSetupRequest? request = null)
    {
        var handler = new ScriptedHandler(script);
        var bridge = new LmuSimulatorBridge(
            new LmuRestClient(new HttpClient(handler) { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }),
            () => @"C:\nowhere");

        return (await bridge.SetUpWeekendAsync(request ?? Request(), CancellationToken.None), handler.Calls, handler);
    }

    private static LmuWeekendSetupRequest Request(string? season = Season) => new(
        season,
        "track-1",
        "car-1",
        "LMGT3",
        ["GT3"],
        ParticipantCount: 2,
        AiDifficulty: 95,
        [
            Timed(SessionKind.Practice, 30),
            Timed(SessionKind.Qualifying, 15),
            Timed(SessionKind.Race, 10),
        ]);

    private static LmuWeekendSession Timed(SessionKind kind, int minutes) =>
        new(kind, DryCurve, DryRoad, TimeSpan.FromMinutes(minutes));

    private static IReadOnlyList<LmuWeatherNode> DryCurve { get; } =
        [.. Enumerable.Repeat(new LmuWeatherNode(LmuSkyCover.Clear, 0), 5)];

    private static LmuRoadState DryRoad { get; } = new(LmuTrackRubber.Natural, LmuStandingWater.Dry);

    private static Dictionary<string, (HttpStatusCode, string)> HappyScript()
    {
        var script = BaseScript();
        script["requestPreset"] = (HttpStatusCode.OK,
            """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":10},"Race Conditions":{"Run Practice1":false,"Run Practice2":false,"Num Qual Sessions":0,"Num Race Sessions":1}},"Grid":[]}""");
        script["generateSaveFileFromSessionPreset"] = (HttpStatusCode.OK, """{"uniqueSessionID":1234567890,"SessionPreset":{"Player":{}}}""");
        script["loadGame"] = (HttpStatusCode.OK, "{}");
        script["/navigation/state"] = (HttpStatusCode.OK, LoadedNavState);
        return script;
    }

    // ---- ordering / season --------------------------------------------------

    [Fact]
    public async Task GeneratedNativeWeekendIdIsRetainedAndMissingIdentityNeverLoads()
    {
        var happy = await RunChain(HappyScript());
        Assert.True(happy.Report.Ok);
        Assert.Equal(1234567890, happy.Report.NativeSessionId);
        Assert.NotNull(happy.Report.NativeLoadWindow);

        var script = HappyScript();
        script["generateSaveFileFromSessionPreset"] = (HttpStatusCode.OK, """{"SessionPreset":{"Player":{}}}""");
        var missing = await RunChain(script);
        Assert.False(missing.Report.Ok);
        Assert.DoesNotContain(missing.Calls, call => call.Contains("loadGame"));
    }

    [Fact]
    public async Task NativeIdentityMustBePersistedBeforeTheGameIsLoaded()
    {
        var handler = new ScriptedHandler(HappyScript());
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");
        await Assert.ThrowsAsync<IOException>(() => bridge.SetUpWeekendAsync(Request(), CancellationToken.None,
            (nativeId, _) =>
            {
                Assert.Equal(1234567890, nativeId);
                return Task.FromException(new IOException("identity commit failed"));
            }));
        Assert.DoesNotContain(handler.Calls, call => call.Contains("loadGame"));
    }

    [Theory]
    [InlineData("elms2025", true)]
    [InlineData("wec2025", false)]
    public async Task OwnershipPreparationSelectsExactSeasonOnlyWhenNeeded(string initialSeason, bool expectsWrite)
    {
        var script = BaseScript();
        script["/navigation/state"] = (HttpStatusCode.OK,
            """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_MAIN_MENU","gameState":"GSTATE_SETUP","gameSession":"RACE1"}}""");
        var handler = new ScriptedHandler(script);
        handler.Dynamic = (path, calls) => path.Contains("getCurrentChampTemplate")
            ? (HttpStatusCode.OK, $"\"{(calls.Any(c => c.Contains("setCurrentChampionshipTemplate")) ? Season : initialSeason)}\"")
            : null;
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");

        Assert.Null(await bridge.PrepareSeasonAsync(Season, CancellationToken.None));
        Assert.Equal(expectsWrite, handler.Calls.Any(c => c.Contains("setCurrentChampionshipTemplate")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedGarageCanReturnToMenuButCooldownDrivingIsNeverInterrupted(bool realtime)
    {
        var script = BaseScript();
        script["/navigation/state"] = (HttpStatusCode.OK,
            """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_EVENT","gameState":"GSTATE_DYN","gamePhase":"CHECKERED","settingMode":"SETTING_GRANDPRIX"}}"""
                .Replace("NAV_EVENT", realtime ? "NAV_REALTIME" : "NAV_EVENT", StringComparison.Ordinal));
        var handler = new ScriptedHandler(script);
        handler.Dynamic = (path, calls) => path == "/navigation/state" && calls.Contains("/navigation/action/NAV_TO_MAIN_MENU")
            ? (HttpStatusCode.OK, """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_MAIN_MENU","gameState":"GSTATE_SETUP"}}""") : null;
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");
        var reason = await bridge.PrepareSeasonAsync(Season, CancellationToken.None);
        if (realtime)
        {
            Assert.NotNull(reason);
            Assert.DoesNotContain(handler.Requests, r => r.Method == "POST");
        }
        else
        {
            Assert.Null(reason);
            Assert.True(handler.Calls.IndexOf("/rest/sessions/returnToMonitor") < handler.Calls.IndexOf("/navigation/action/NAV_TO_MAIN_MENU"));
        }
        Assert.DoesNotContain(handler.Calls, p => p.Contains("startRace") || p.Contains("/drive"));
    }

    [Theory]
    [InlineData("GSTATE_DYN", false)]
    [InlineData("GSTATE_SETUP", true)]
    public async Task OwnershipPreparationDoesNotChangeAnActiveOrLoadingSession(string gameState, bool loading)
    {
        var script = BaseScript();
        script["/navigation/state"] = (HttpStatusCode.OK,
            new JsonObject { ["loadingStatus"] = new JsonObject { ["loading"] = loading },
                ["state"] = new JsonObject { ["navigationState"] = "NAV_MAIN_MENU", ["gameState"] = gameState } }.ToJsonString());
        var handler = new ScriptedHandler(script);
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");

        Assert.NotNull(await bridge.PrepareSeasonAsync(Season, CancellationToken.None));
        Assert.DoesNotContain(handler.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task SetsTheSeasonBeforeItAsksTheGameForAnythingElse()
    {
        var (_, _, handler) = await RunChain(HappyScript());

        var firstWrite = handler.Requests.First(entry => entry.Method == "POST");
        Assert.Contains("setCurrentChampionshipTemplate", firstWrite.Path);
        Assert.Equal(Season, JsonNode.Parse(firstWrite.Body!)!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task StopsWhenTheGameReportsADifferentSeasonThanTheOneRequested()
    {
        var script = HappyScript();
        script["getCurrentChampTemplate"] = (HttpStatusCode.OK, "\"elms2025\"");

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("getTracksInSeries"));
        Assert.Contains(report.Checks, check => check is { Name: "Season", Status: LmuCheckStatus.Mismatch });
    }

    [Fact]
    public async Task StopsWhenTheRequestNamesNoSeason()
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request(season: null));

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("setCurrentChampionshipTemplate"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("no LMU season"));
    }

    // ---- empty-body requestPreset -------------------------------------------

    [Fact]
    public async Task RequestsThePresetWithAnEmptyBodyUnderTheJsonContentType()
    {
        // Four distinguishable forms, one of which works: empty body + CT application/json.
        // The header is what the game gates on, so the body being empty is only half the assertion.
        var (_, _, handler) = await RunChain(HappyScript());

        var requestPreset = handler.Requests.First(entry => entry.Path.Contains("requestPreset"));
        Assert.Equal(string.Empty, requestPreset.Body);
        Assert.Equal("application/json", requestPreset.ContentType);
    }

    // ---- circuit-breakers ---------------------------------------------------

    [Fact]
    public async Task StopsBeforeGeneratingASaveWhenRequestPresetReturnsBareNull()
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK, "null");

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.DoesNotContain(calls, call => call.Contains("loadGame"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("no preset was produced"));
    }

    [Fact]
    public async Task StopsWhenThePresetHasNoPlayerSection()
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK, """{"unexpected":true}""");

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("Player"));
    }

    [Fact]
    public async Task StopsWhenThePresetHasNoRaceConditionsSection()
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK,
            """{"Player":{"Game Options":{"Race Time":10}},"Grid":[]}""");

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("Race Conditions"));
    }

    [Theory]
    [InlineData("""{"grid":[],"maxVehiclesAllowed":38}""")]
    [InlineData("""{"GT3":0}""")]
    public async Task StopsBeforeGeneratingASaveWhenTheGridComesBackWithoutEntries(string body)
    {
        var script = HappyScript();
        script["Championship/getGrid"] = (HttpStatusCode.OK, body);

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.DoesNotContain(calls, call => call.Contains("loadGame"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("no grid entries"));
    }

    [Fact]
    public async Task StopsBeforeGeneratingASaveWhenTheLengthDidNotTake()
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK, FullPreset);

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.Contains(report.Checks, check => check is { Name: "Length", Status: LmuCheckStatus.Mismatch });
    }

    // ---- AI difficulty ------------------------------------------------------

    [Fact]
    public async Task WritesAiDifficultyAsAnAbsoluteValueThroughTheOptionsEndpoint()
    {
        var (report, _, handler) = await RunChain(HappyScript());

        var write = handler.Requests.First(entry => entry.Path.Contains("/rest/options/long"));
        var payload = JsonNode.Parse(write.Body!)!;
        Assert.Equal("GAMEOPT_ai_driverstrength", payload["optionEntry"]!.GetValue<string>());
        Assert.Equal(95, payload["value"]!.GetValue<int>());

        Assert.Contains(report.Checks, check => check is { Name: "AI difficulty", Status: LmuCheckStatus.Verified });
    }

    [Theory]
    [InlineData(101)]
    [InlineData(105)]
    [InlineData(140)]
    public async Task RejectsAiDifficultyOutsideTheProductRangeBeforeAnyCall(double ai)
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request() with { AiDifficulty = ai });

        Assert.False(report.Ok);
        Assert.Empty(calls); // zero REST calls
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("outside the product range 75..100"));
    }

    [Fact]
    public async Task RejectsNonFiniteAiDifficultyBeforeAnyCall()
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request() with { AiDifficulty = double.NaN });

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("not a finite number"));
    }

    // ---- entry validation (zero REST calls) ---------------------------------

    [Fact]
    public async Task RejectsEmptyGridClassesBeforeAnyCall()
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request() with { GridClasses = [] });

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("GridClasses"));
    }

    [Fact]
    public async Task RejectsEmptySessionsBeforeAnyCall()
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request() with { Sessions = [] });

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("at least one session"));
    }

    [Fact]
    public async Task RejectsDuplicateSessionKindsBeforeAnyCall()
    {
        var request = Request() with
        {
            Sessions = [Timed(SessionKind.Race, 10), Timed(SessionKind.Race, 15)],
        };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("duplicates"));
    }

    [Fact]
    public async Task RejectsANonPositiveSessionLengthBeforeAnyCall()
    {
        var (report, calls, _) = await RunChain(HappyScript(), Request() with { Sessions = [Timed(SessionKind.Race, 0)] });

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("positive duration"));
    }

    [Fact]
    public async Task RejectsAnInvalidRoadEnumBeforeAnyCall()
    {
        var request = Request() with
        {
            Sessions =
            [
                new LmuWeekendSession(
                    SessionKind.Race,
                    DryCurve,
                    new LmuRoadState((LmuTrackRubber)99, LmuStandingWater.Dry),
                    TimeSpan.FromMinutes(10)),
            ],
        };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("Road.Rubber"));
    }

    [Fact]
    public async Task RejectsASubMinuteDurationThatEncodesToZeroBeforeAnyCall()
    {
        // One second is a positive TimeSpan, but it rounds to 0 minutes — the value the bridge
        // actually writes — so it must be rejected before any REST call.
        var request = Request() with
        {
            Sessions = [new LmuWeekendSession(SessionKind.Race, DryCurve, DryRoad, TimeSpan.FromSeconds(1))],
        };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("encoded length must be positive"));
    }

    [Fact]
    public async Task RejectsADurationWhoseEncodedMinutesOverflowIntBeforeAnyCall()
    {
        // 3e9 minutes exceeds int.MaxValue, so the (int)Math.Round(TotalMinutes) encoding would
        // wrap; reject it before any REST call (no invented game cap).
        var request = Request() with
        {
            Sessions = [new LmuWeekendSession(SessionKind.Race, DryCurve, DryRoad, TimeSpan.FromMinutes(3_000_000_000d))],
        };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("not representable as an int"));
    }

    [Fact]
    public async Task RejectsNullWeatherBeforeAnyCall()
    {
        var request = Request() with
        {
            Sessions = [new LmuWeekendSession(SessionKind.Race, null!, DryRoad, TimeSpan.FromMinutes(10))],
        };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("Weather is required"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RejectsNullOrBlankGridClassEntriesBeforeAnyCall(string? entry)
    {
        var request = Request() with { GridClasses = [entry!] };

        var (report, calls, _) = await RunChain(HappyScript(), request);

        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("null or blank"));
    }

    [Fact]
    public async Task Season_without_generic_defaults_uses_the_owned_target_track_defaults()
    {
        var handler = new ScriptedHandler(HappyScript());
        handler.Dynamic = (path, calls) => path.Contains("getDefaultPresetForTrack")
            && calls.Count(call => call.Contains("getDefaultPresetForTrack")) == 1
                ? (HttpStatusCode.OK, """{"Player":{"Game Options":null,"Race Conditions":null}}""") : null;
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");
        await bridge.SetUpWeekendAsync(Request(), CancellationToken.None);
        var defaults = handler.Requests.Where(r => r.Path.Contains("getDefaultPresetForTrack")).ToArray();
        Assert.True(defaults.Length >= 2);
        Assert.Contains("SPAWEC", defaults[1].Body);
        Assert.Contains(handler.Calls, call => call.Contains("/rest/race/track"));
    }

    // ---- default-preset structural guard ------------------------------------

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"error":"nope"}""")]
    [InlineData("""{"Player":{"Game Options":{}}}""")]
    public async Task StopsBeforeApplyingAPartialDefaultPreset(string body)
    {
        var script = HappyScript();
        script["getDefaultPresetForTrack"] = (HttpStatusCode.OK, body);

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("getTracksInSeries"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("not a full session preset"));
    }

    // ---- preset mutation ----------------------------------------------------

    [Theory]
    [InlineData(SessionKind.Practice, 1, true)]
    [InlineData(SessionKind.Race, 1, true)]
    [InlineData(SessionKind.Race, 0, false)]
    public async Task Formation_lap_uses_single_player_encoding(SessionKind kind, int actual, bool expected)
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK,
            """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":10,"practice length":10,"Fuel Consumption Multiplier":1,"Tire Wear Multiplier":1},"Race Conditions":{"PrivateQualifying":0,"Formation Lap":1}},"Grid":[]}""");
        script["requestPreset"] = (HttpStatusCode.OK, script["requestPreset"].Item2.Replace("\"Formation Lap\":1", $"\"Formation Lap\":{actual}"));
        script["/rest/sessions/amount"] = (HttpStatusCode.OK,
            kind == SessionKind.Practice ? """{"PRACTICE":1,"QUALIFY":0,"RACE":0}""" : """{"PRACTICE":0,"QUALIFY":0,"RACE":1}""");
        var request = Request() with { Sessions = [Timed(kind, 10)], Rules = new LmuRaceRules(1, 1, false, 4) };

        var (report, calls, _) = await RunChain(script, request);

        Assert.Equal(expected, report.Ok);
        Assert.Equal(expected, calls.Any(path => path.Contains("loadGame")));
    }

    [Fact]
    public async Task Unsupported_single_player_start_is_rejected_before_setup()
    {
        var request = Request() with { Sessions = [Timed(SessionKind.Race, 10)], Rules = new LmuRaceRules(1, 1, false, 0) };
        var (report, calls, _) = await RunChain(HappyScript(), request);
        Assert.False(report.Ok);
        Assert.Empty(calls);
        Assert.Contains(report.Steps, step => step.Detail.Contains("start procedure is unsupported"));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(4, false)]
    public async Task Authored_time_scale_is_written_and_must_read_back(int actual, bool succeeds)
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK,
            """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":10,"Fuel Consumption Multiplier":3,"Tire Wear Multiplier":3},"Race Conditions":{"PrivateQualifying":0,"Formation Lap":1,"RaceTimeScale":6}},"Grid":[]}""".Replace("\"RaceTimeScale\":6", $"\"RaceTimeScale\":{actual}"));
        script["/rest/sessions/amount"] = (HttpStatusCode.OK, """{"PRACTICE":0,"QUALIFY":0,"RACE":1}""");
        var request = Request() with { Sessions = [Timed(SessionKind.Race, 10)], Rules = new LmuRaceRules(3, 3, false, 4) { TimeScale = 6 } };
        var (report, calls, handler) = await RunChain(script, request);
        Assert.Equal(succeeds, report.Ok);
        Assert.Equal(succeeds, calls.Any(path => path.Contains("loadGame")));
        var applied = JsonNode.Parse(handler.Requests.Last(entry => entry.Path.Contains("applyPreset")).Body!)!;
        Assert.Equal(6, applied["Player"]!["Race Conditions"]!["RaceTimeScale"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    public async Task SoloQualifyingRequiresPlayerOnlyGridReadbackBeforeLoading(int readbackCars, bool playerOnly)
    {
        var script = HappyScript();
        script["requestPreset"] = (HttpStatusCode.OK,
            """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":15,"qualifying length":15},"Race Conditions":{}},"Grid":["car-1"]}""");
        if (!playerOnly)
            script["requestPreset"] = (HttpStatusCode.OK,
                """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":15},"Race Conditions":{}},"Grid":["car-1","opponent"]}""");
        if (readbackCars == 0)
            script["requestPreset"] = (HttpStatusCode.OK,
                """{"Player":{"Game Options":{"Race Finish Criteria":2,"Race Time":15,"Opponents":0},"Race Conditions":{}},"Grid":[]}""");
        script["/rest/sessions/amount"] = (HttpStatusCode.OK, """{"PRACTICE":0,"QUALIFY":1,"RACE":0,"WARMUP":0}""");
        script["Championship/getGrid"] = (HttpStatusCode.OK, """{"grid":[]}""");
        var request = Request() with { Solo = true, ParticipantCount = 0, Sessions = [Timed(SessionKind.Qualifying, 15)] };
        var (report, calls, handler) = await RunChain(script, request);
        Assert.Equal(playerOnly, report.Ok);
        Assert.DoesNotContain(calls, p => p.Contains("startRace"));
        Assert.Contains(calls, p => p.Contains("Championship/getGrid"));
        var preset = JsonNode.Parse(handler.Requests.Last(r => r.Path.Contains("applyPreset")).Body!)!;
        Assert.Equal("car-1", Assert.Single(preset["Grid"]!.AsArray())!.GetValue<string>());
        Assert.Equal(15, preset["Player"]!["Game Options"]!["qualifying length"]!.GetValue<int>());
        Assert.Equal(0, preset["Player"]!["Game Options"]!["Opponents"]!.GetValue<int>());
        Assert.Equal(1, preset["Player"]!["Race Conditions"]!["Num Qual Sessions"]!.GetValue<int>());
        Assert.Equal(0, preset["Player"]!["Race Conditions"]!["Num Race Sessions"]!.GetValue<int>());
        Assert.Equal(playerOnly, calls.Any(p => p.Contains("loadGame")));
    }

    [Fact]
    public async Task SendsTheMutatedPresetToApplyAndToSaveGeneration()
    {
        var (report, _, handler) = await RunChain(HappyScript());

        Assert.True(report.Ok);

        var bodies = new[]
        {
            handler.Requests.Last(entry => entry.Path.Contains("applyPreset")).Body,
            handler.Requests.Last(entry => entry.Path.Contains("generateSaveFileFromSessionPreset")).Body,
        };

        foreach (var body in bodies)
        {
            Assert.NotNull(body);

            var options = JsonNode.Parse(body!)!["Player"]!["Game Options"]!;
            // All three race keys, not just the two.
            Assert.Equal(10, (int)options["Race Time"]!);
            Assert.Equal(2, (int)options["Race Finish Criteria"]!);
            Assert.Equal(10 / 1440.0, (double)options["Race Length"]!, 6);
            // Lower-cased, next to the title-cased race keys.
            Assert.Equal(30, (int)options["practice length"]!);
            Assert.Equal(15, (int)options["qualifying length"]!);
            Assert.Equal(1, (int)options["Drivers Per Vehicle Player"]!);
        }
    }

    [Fact]
    public async Task SwitchesOnExactlyTheSessionsTheWeekendAuthorised()
    {
        var (report, _, handler) = await RunChain(HappyScript());

        Assert.True(report.Ok);

        var conditions = JsonNode.Parse(
            handler.Requests.Last(entry => entry.Path.Contains("applyPreset")).Body!)!["Player"]!["Race Conditions"]!;

        Assert.True((bool)conditions["Run Practice1"]!);
        Assert.Equal(1, (int)conditions["Num Qual Sessions"]!);
        Assert.Equal(1, (int)conditions["Num Race Sessions"]!);
        Assert.False((bool)conditions["Run Practice2"]!);
        Assert.False((bool)conditions["Run Warmup"]!);
    }

    [Fact]
    public async Task TurnsTrackLimitEnforcementOnSoThatCutsReachTheResultFile()
    {
        var (report, _, handler) = await RunChain(HappyScript());

        Assert.True(report.Ok);

        var conditions = JsonNode.Parse(
            handler.Requests.Last(entry => entry.Path.Contains("applyPreset")).Body!)!["Player"]!["Race Conditions"]!;

        Assert.Equal(1, (int)conditions["Track Limits Rules"]!);
    }

    [Fact]
    public async Task ReportsTheAuthoredFieldSizeAgainstTheGridTheGameActuallyBuilt()
    {
        var request = Request() with { ParticipantCount = 24 };

        var (report, _, _) = await RunChain(HappyScript(), request);

        Assert.True(report.Ok);
        Assert.Contains(report.Checks, check => check is { Name: "Participants", Expected: "24", Actual: "2", Status: LmuCheckStatus.Mismatch });
    }

    // ---- read-backs ---------------------------------------------------------
    [Theory]
    [InlineData(LmuGridMode.SeasonPreset, false)]
    [InlineData(LmuGridMode.FullGrid, true)]
    public async Task SendsNativeGridModeAndMixedClassFilterAndKeepsPlayerFirst(LmuGridMode mode, bool full)
    {
        var (report, _, handler) = await RunChain(HappyScript(), Request() with
        {
            GridMode = mode, GridClasses = ["Hyper", "LMP2", "GT3"], ParticipantCount = 0
        });
        Assert.True(report.Ok);
        var gridRequest = JsonNode.Parse(handler.Requests.Single(r => r.Path.Contains("Championship/getGrid")).Body!)!;
        Assert.Equal(full, gridRequest["fullGrid"]!.GetValue<bool>());
        Assert.Equal(new[] { "Hyper", "LMP2", "GT3" }, gridRequest["Filter"]!.AsArray().Select(n => n!.GetValue<string>()));
        var preset = JsonNode.Parse(handler.Requests.Last(r => r.Path.Contains("applyPreset")).Body!)!;
        Assert.Equal("car-1", preset["Grid"]![0]!.GetValue<string>());
        Assert.Equal(3, preset["Grid"]!.AsArray().Count);
        Assert.Contains(report.Checks, c => c.Name == "Participants" && c.Actual == "2" && c.Status == LmuCheckStatus.Verified);
    }

    [Fact]
    public async Task GridPreviewRestoresMenuSelectionsWithoutLoadingOrGeneratingASave()
    {
        const string original = """{"Player":{"Game Options":{},"Race Conditions":{}},"Grid":["original-car"]}""";
        var script = BaseScript();
        script["/navigation/state"] = (HttpStatusCode.OK,
            """{"loadingStatus":{"loading":false,"track":{"sceneDesc":"SPAWEC"}},"state":{"navigationState":"NAV_MAIN_MENU","gameState":"GSTATE_SETUP"}}""");
        script["/rest/race/track"] = (HttpStatusCode.OK, OwnedTrack);
        script["requestPreset"] = (HttpStatusCode.OK, original);
        var handler = new ScriptedHandler(script);
        handler.Dynamic = (path, calls) => path.Contains("getCurrentChampTemplate")
            ? (HttpStatusCode.OK, calls.Count(p => p.Contains("getCurrentChampTemplate")) == 2 ? "\"wec2024\"" : "\"wec2025\"") : null;
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(handler)
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => @"C:\nowhere");
        var preview = await bridge.PreviewGridAsync(Request("wec2024"), CancellationToken.None);
        Assert.Equal(2, preview.OpponentCount);
        Assert.Equal(original, handler.Requests.Last(r => r.Path.Contains("applyPreset")).Body);
        Assert.Equal("original-car", JsonNode.Parse(handler.Requests.Last(r => r.Path.Contains("SetCurrentVehicle")).Body!)!["id"]!.GetValue<string>());
        Assert.DoesNotContain(handler.Calls, p => p.Contains("generateSave") || p.Contains("loadGame") || p.Contains("startRace"));
        Assert.Equal("wec2025", JsonNode.Parse(handler.Requests.Last(r => r.Path.Contains("setCurrentChampionshipTemplate")).Body!)!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChecksTheScheduledSessionsAgainstTheGamesOwnCountRatherThanItsOwnWrite()
    {
        var script = HappyScript();
        script["/rest/sessions/amount"] = (HttpStatusCode.OK, """{"PRACTICE":0,"QUALIFY":1,"RACE":1,"WARMUP":0}""");

        var (report, _, _) = await RunChain(script);

        var sessions = Assert.Single(report.Checks, check => check.Name == "Sessions");
        Assert.Equal("PRACTICE + QUALIFY + RACE", sessions.Expected);
        Assert.Equal("QUALIFY + RACE", sessions.Actual);
        Assert.Equal(LmuCheckStatus.Mismatch, sessions.Status);

        // A weekend that lost its practice session is still worth driving; this colours a row.
        Assert.True(report.Ok);
    }

    [Fact]
    public async Task StopsWhenTheRequestedTrackIsNotOwnedInTheSeason()
    {
        var script = HappyScript();
        script["getTracksInSeries"] = (HttpStatusCode.OK,
            """[{"id":"track-1","name":"4 Hours of Imola","sceneDesc":"IMOLAELMS","owned":false}]""");

        var (report, calls, _) = await RunChain(script);

        Assert.False(report.Ok);
        Assert.DoesNotContain(calls, call => call.Contains("generateSaveFileFromSessionPreset"));
        Assert.Contains(report.Steps, step => !step.Ok && step.Detail.Contains("No owned track"));
    }
}
