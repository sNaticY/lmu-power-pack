using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

/// <summary>
/// Offline three-round series harness. It binds rounds through the production series transition,
/// dispatches each round through the real run/finality/settlement services, and never touches LMU.
/// </summary>
internal sealed class SeriesSettlementFixture : IDisposable
{
    internal const string RulesVersion = "series-rules-v1";
    internal static readonly CareerId Career = new("series-career");
    internal static readonly EventId Event = new("series-event");
    internal static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);
    internal static readonly string[] TrackIds = ["track-a", "track-b", "track-c"];
    internal static readonly string[] CarIds = ["car-a", "car-b", "car-c"];

    private static CareerContentNode Node { get; } = new(
        Event.Value, "Three Round Series", "Round 1", 10, 10, "", LicenseGrade.R, 0, [],
        "series-overall", "Overall",
        [new CareerContentGoal("series-overall-points", "Score 50 championship points", 1,
            GoalPredicate.ChampionshipPointsAtLeast(50))],
        Profile(0),
        Type: EventType.Championship,
        Rounds:
        [
            new("series-round-1", "Round 1", "Venue A", [FinishGoal("series-r1-finish")], Profile(0)),
            new("series-round-2", "Round 2", "Venue B", [FinishGoal("series-r2-finish")], Profile(1)),
            new("series-round-3", "Round 3", "Venue C",
                [FinishGoal("series-r3-finish"), PodiumGoal("series-r3-podium")], Profile(2))
        ]);

    internal static EventContent Content { get; } = CreateContent();
    internal static EventContent SameTrackContent { get; } = CreateSameTrackContent();
    internal static readonly StageId[] Stages = Content.Definition.Stages.Select(stage => stage.Id).ToArray();

    private static EventContent CreateSameTrackContent() =>
        (Node with
        {
            Rounds = Node.Rounds!.Select(round => round with { Execution = Profile(0) }).ToArray()
        }).Build("series-test-v1", RulesVersion).ForCar(CarIds[0]);

    /// <summary>Authored pack carrying a per-round exact dispatch for the production coordinator.</summary>
    internal static CareerContentPack Pack(string saveRoot) => new(1, "series-test-v1", RulesVersion,
    [
        Node with
        {
            Rounds = Node.Rounds!.Select((round, index) => round with
            {
                Dispatch = new DispatchProfile(
                    DispatchProfile.Version,
                    new ReviewedMapping(TrackIds[index], CarIds[0], FactsTestData.TrackData,
                        "SERIES_SCENE", CarIds[0] + ".VEH", "series test reviewed mapping"),
                    saveRoot, "Player",
                    [new(SessionKind.Qualifying, "SERIES_SCENE", "Series Car"),
                     new(SessionKind.Race, "SERIES_SCENE", "Series Car")],
                    ImmutableDictionary<string, LmuSessionPhase>.Empty)
            }).ToArray()
        }
    ]);

    private static ExecutionProfile Profile(int index) => new(
            "wec2026",
            TrackIds[index],
            CarIds[index],
            "LMGT3",
            ["GT3"],
            20,
            AiProfile.Manual(95, 0),
            [
                new SessionProfile(SessionKind.Qualifying, TimeSpan.FromMinutes(5), Dry(), DryRoad(), LmuRaceStartTime.Afternoon),
                new SessionProfile(SessionKind.Race, TimeSpan.FromMinutes(10), Dry(), DryRoad(), LmuRaceStartTime.Afternoon)
            ],
            WearMultiplier: 1,
            new TrackLayoutProfile("layout-" + index, 10 + index, "series-test",
                LMUPowerPack.Settlement.RealFacts.RealFactsVersions.ReaderVersion, FactsTestData.TrackData));

    private static EventContent CreateContent() =>
        Node.Build("series-test-v1", RulesVersion).ForCar(CarIds[0]);

    private static CareerContentGoal FinishGoal(string id) =>
        new(id, "Finish the GT3 race", 1, GoalPredicate.Finished());

    private static CareerContentGoal PodiumGoal(string id) =>
        new(id, "GT3 class podium", 1, GoalPredicate.ClassPositionAtMost(3));

    private static ImmutableArray<LmuWeatherNode> Dry() => ImmutableArray.Create(
        new LmuWeatherNode(LmuSkyCover.Clear, 0),
        new LmuWeatherNode(LmuSkyCover.Clear, 0),
        new LmuWeatherNode(LmuSkyCover.Clear, 0),
        new LmuWeatherNode(LmuSkyCover.Clear, 0),
        new LmuWeatherNode(LmuSkyCover.Clear, 0));

    private static LmuRoadState DryRoad() => new(LmuTrackRubber.Natural, LmuStandingWater.Dry);

    internal string Root { get; }
    internal OfficialCareerStore Store { get; }
    internal LmuEvidenceStore Evidence { get; }
    internal OfficialFinalityService Finality { get; }
    internal OfficialSettlementService Settlement { get; }
    internal OfficialRunService Runs { get; }
    internal string SaveRoot { get; }
    internal string InstallDirectory { get; }
    private readonly LmuAutomationCoordinator _automation;
    private readonly LmuRunStore _runStore;
    internal OfficialAttemptBinding Binding { get; private set; } = null!;
    internal int CurrentRound { get; private set; } = -1;
    internal SessionId QualifyingSession => Binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
    internal SessionId RaceSession => Binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;

    private SeriesSettlementFixture(string root, OfficialCareerStore store, LmuEvidenceStore evidence,
        OfficialFinalityService finality, OfficialSettlementService settlement, OfficialRunService runs,
        string saveRoot, string install, LmuAutomationCoordinator automation, LmuRunStore runStore)
    {
        Root = root; Store = store; Evidence = evidence; Finality = finality; Settlement = settlement;
        Runs = runs; SaveRoot = saveRoot; InstallDirectory = install; _automation = automation;
        _runStore = runStore;
    }

    /// <summary>A run service with a test clock, for coordinator calls that bind at real time.</summary>
    internal OfficialRunService RunsAt(Func<DateTime> clock) => new(Store, _automation, _runStore, clock);

    internal static async Task<SeriesSettlementFixture> CreateAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new OfficialCareerStore(root);
        var evidence = new LmuEvidenceStore(root);
        var runs = new LmuRunStore(root);
        var settings = new LmuSettingsStore(root);
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = install
        });
        var resultsRoot = LmuResultWatcher.ResultsDirectoryFor(install);
        Directory.CreateDirectory(resultsRoot);
        var saveRoot = Path.Combine(root, "saves");
        Directory.CreateDirectory(Path.Combine(saveRoot, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saveRoot, "Backup Saves"));

        var ownership = Ownership.Of(
            cars: [CarIds[0]],
            tracks: TrackIds,
            seasons: ["wec2026"]);
        await store.CreateAsync(Career, ownership);
        await store.MutateAsync(Career, null, (current, _) => (current with
        {
            Entry = new CareerEntry("Series driver", 95, "Manual"),
            Revision = checked(current.Revision + 1)
        }, true), CancellationToken.None);
        ConfigureRace(0, "Finished Normally", 1);
        ConfigureRace(1, "Finished Normally", 1);
        ConfigureRace(2, "Finished Normally", 1);
        Bridge.QualifyingFinish = "Finished Normally";

        var bridge = new Bridge();
        var automation = new LmuAutomationCoordinator(bridge, new Launcher(), settings, runs, evidence);
        return new SeriesSettlementFixture(root, store, evidence,
            new OfficialFinalityService(store, evidence, () => Now.AddMinutes(8)),
            new OfficialSettlementService(store, evidence, () => Now.AddMinutes(10)),
            new OfficialRunService(store, automation, runs, () => Now.AddMinutes(1)), saveRoot, install,
            automation, runs);
    }

    /// <summary>Bind one round through the production series transition (first round enters the edition).</summary>
    internal async Task<OfficialAttemptBinding> BindRoundAsync(int index, string? carId = null)
    {
        var kind = new[] { SessionKind.Qualifying, SessionKind.Race };
        var binding = await Store.MutateAsync(Career, null, (current, all) =>
        {
            if (index == 0)
            {
                var temp = current.Career with
                {
                    Owned = Ownership.Of(cars: [CarIds[0]], tracks: TrackIds, seasons: ["wec2026"]),
                    OwnershipConfirmed = true
                };
                var entry = AttemptGate.TryEnterAcrossCareers(temp, [temp], Content.Definition,
                    new ContentCatalog([Content.Definition]));
                if (entry is not CrossSlotEntryResult.Entered entered)
                    throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                        "The series entry gate did not admit the test career.");
                var seed = current with
                {
                    Career = entered.Career,
                    SeriesPlan = OfficialSeriesBinding.CreatePlan(Content)
                };
                var (next, firstBinding) = OfficialSeriesBinding.BindRound(seed, 0, carId ?? CarIds[0],
                    kind, Now, Content);
                return (next with { Revision = checked(current.Revision + 1) }, firstBinding);
            }
            var (bound, nextBinding) = OfficialSeriesBinding.BindRound(current, index,
                carId ?? CarIds[0], kind, Now, Content);
            return (bound with { Revision = checked(current.Revision + 1) }, nextBinding);
        }, CancellationToken.None);
        Binding = binding;
        CurrentRound = index;
        return binding;
    }

    internal async Task StartRoundAsync()
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        Binding = snapshot.ActiveBinding ?? throw new InvalidOperationException("No active round binding.");
        var round = snapshot.SeriesPlan!.Rounds[CurrentRound < 0 ? snapshot.Career.ActiveAttempt!.NextStageIndex : CurrentRound];
        var execution = round.Execution;
        var request = execution.ToWeekendSetupRequest();
        var layout = new OfficialLayoutMapping(execution.Layout.LayoutKey, execution.Layout.TurnCount,
            execution.Layout.Source, execution.Layout.RulesVersion, FactsTestData.TrackData,
            execution.TrackAssetId);
        var control = new OfficialExecutionControl(SaveRoot, "series-mapping-v1", "series-freeze-" + CurrentRound,
            [
                new(SessionKind.Qualifying, "SERIES_SCENE", "Series Car", 5, execution.CarAssetId),
                new(SessionKind.Race, "SERIES_SCENE", "Series Car", 10, execution.CarAssetId)
            ], "Player", execution.CarAssetId + ".VEH", layout);
        await Runs.StartEligibleAsync(Career, Binding.AttemptId, request, control, false,
            snapshot.Revision);
    }

    internal async Task SettleRoundAsync(bool expectDnf = false, bool startRun = true,
        bool expectQualifyingDnf = false)
    {
        if (startRun) await StartRoundAsync();
        var snapshot = (await Store.LoadAsync(Career))!;
        var binding = snapshot.ActiveBinding ?? throw new InvalidOperationException("No active round binding.");
        var qualifyingSession = binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
        var raceSession = binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
        if (expectQualifyingDnf)
        {
            var qualifyingRefresh = await Finality.RefreshSavesAsync(Career, binding.AttemptId,
                Guid.NewGuid(), snapshot.Revision);
            var qualifyingMatch = qualifyingRefresh.Sessions.Single(s => s.Kind == SessionKind.Qualifying);
            Assert.True(qualifyingMatch.CanConfirmFinalDnf, qualifyingMatch.Reason);
            var qualifyingDecision = await Finality.DecideSaveAsync(Career, binding.AttemptId,
                qualifyingSession, Guid.NewGuid(), qualifyingRefresh.Revision, qualifyingRefresh.RefreshId!,
                OfficialSaveDecisionKind.FinalDnf, "series fixture qualifying DNF");
            Assert.True(qualifyingDecision.Status == OfficialFinalityStatus.Applied, qualifyingDecision.Reason);
            var settledQualifying = await Settlement.SettleAsync(Career, binding.AttemptId,
                qualifyingSession, Guid.NewGuid(), (await Store.LoadAsync(Career))!.Revision);
            Assert.True(settledQualifying.Status == OfficialSettlementStatus.Applied,
                settledQualifying.Reason);
            return;
        }
        var qualifying = await Settlement.SettleAsync(Career, binding.AttemptId, qualifyingSession,
            Guid.NewGuid(), snapshot.Revision);
        Assert.True(qualifying.Status == OfficialSettlementStatus.Applied, qualifying.Reason);
        if (expectDnf)
        {
            var refresh = await Finality.RefreshSavesAsync(Career, binding.AttemptId, Guid.NewGuid(),
                (await Store.LoadAsync(Career))!.Revision);
            var raceMatch = refresh.Sessions.Single(s => s.Kind == SessionKind.Race);
            Assert.True(raceMatch.CanConfirmFinalDnf, raceMatch.Reason);
            var decision = await Finality.DecideSaveAsync(Career, binding.AttemptId, raceSession,
                Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
                OfficialSaveDecisionKind.FinalDnf, "series fixture DNF");
            Assert.True(decision.Status == OfficialFinalityStatus.Applied, decision.Reason);
        }
        else
        {
            var finality = await Finality.AssessNormalFinalityAsync(Career, binding.AttemptId, raceSession,
                Guid.NewGuid(), (await Store.LoadAsync(Career))!.Revision);
            Assert.True(finality.Status == OfficialFinalityStatus.Applied, finality.Reason);
        }
        var race = await Settlement.SettleAsync(Career, binding.AttemptId, raceSession,
            Guid.NewGuid(), (await Store.LoadAsync(Career))!.Revision);
        Assert.True(race.Status == OfficialSettlementStatus.Applied, race.Reason);
    }

    internal async Task<OfficialSaveDecisionResult> DecideQualifyingFinalDnfAsync()
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        var binding = snapshot.ActiveBinding ?? throw new InvalidOperationException("No active round binding.");
        var refresh = await Finality.RefreshSavesAsync(Career, binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var qualifying = refresh.Sessions.Single(s => s.Kind == SessionKind.Qualifying);
        Assert.True(qualifying.CanConfirmFinalDnf, qualifying.Reason);
        return await Finality.DecideSaveAsync(Career, binding.AttemptId, qualifying.SessionId,
            Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.FinalDnf, "series fixture qualifying DNF");
    }

    internal async Task<OfficialCareerSnapshot> LoadAsync() => (await Store.LoadAsync(Career))!;

    /// <summary>Align a coordinator-created binding to the fixture's deterministic clock.</summary>
    internal Task AlignBindingClockAsync() => Store.MutateAsync(Career, null, (current, _) =>
        current.ActiveBinding is { } binding
            ? (current with
            {
                ActiveBinding = binding with { BoundAtUtc = Now },
                Revision = checked(current.Revision + 1)
            }, true)
            : (current, false), CancellationToken.None);

    private sealed class Bridge : ILmuBridge
    {
        public string SimulatorId => "LMU";

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new LmuSimulatorStatus(true, "series fixture"));

        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct)
        {
            var index = Array.IndexOf(TrackIds, request.TrackAssetId);
            var names = index >= 0 ? new[] { "Venue " + (char)('A' + index) } : ["Venue A"];
            var nativeId = 5000L + Math.Max(index, 0);
            return Task.FromResult(new LmuWeekendSetupReport(true, [],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(name => new LmuSettingCheck(name, "same", "same", LmuCheckStatus.Verified)).ToArray(),
                names, nativeId,
                new LmuNativeLoadWindow(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1))));
        }

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
            CancellationToken ct)
        {
            var index = Array.IndexOf(TrackIds, expectation.TrackAssetId);
            index = Math.Max(index, 0);
            var qualifying = expectation.Kind == SessionKind.Qualifying;
            var xml = Document(qualifying ? "Qualify1" : "Race",
                qualifying ? 5 : 10,
                qualifying
                    ? (QualifyingFinish == "DNF" ? 0 : 2)
                    : ExpectedPositions[index],
                qualifying ? QualifyingFinish : ExpectedFinishes[index],
                "Venue " + (char)('A' + index), SeriesSettlementFixture.CarIds[0]);
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            doc.Root!.Element("RaceResults")!.AddFirst(new System.Xml.Linq.XElement("TimeString",
                DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
            xml = doc.ToString();
            var path = Path.Combine(Path.GetTempPath(), "opencode", "series-results",
                $"{Guid.NewGuid():N}.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, xml, new UTF8Encoding(false), ct);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return new LmuCollectedSession(LmuRaceResultMapper.ToSessionResult(LmuResultParser.Parse(xml)), [],
                new LmuEvidenceFile(path, bytes.Length, File.GetLastWriteTimeUtc(path),
                    Convert.ToHexString(SHA256.HashData(bytes)), "1.4000",
                    expectation.Kind == SessionKind.Qualifying ? "Qualify1" : "Race",
                    LmuResultParser.Parse(xml).Timestamp, 5000L + index));
        }

        internal static int[] ExpectedPositions { get; set; } = [1, 1, 1];
        internal static string[] ExpectedFinishes { get; set; } =
            ["Finished Normally", "Finished Normally", "Finished Normally"];
        internal static string QualifyingFinish { get; set; } = "Finished Normally";
    }

    internal static void ConfigureRace(int round, string finish, int position)
    {
        Bridge.ExpectedFinishes[round] = finish;
        Bridge.ExpectedPositions[round] = position;
    }

    internal static void ConfigureQualifyingDnf() => Bridge.QualifyingFinish = "DNF";

    internal static string Document(string sessionTag, int minutes, int classPosition, string finishStatus,
        string venue, string carAssetId)
    {
        return $"""
            <rFactorXML><RaceResults><TrackVenue>{venue}</TrackVenue><TrackEvent>{venue}</TrackEvent>
            <TrackData>{FactsTestData.TrackData}</TrackData>
            <{sessionTag}><Minutes>{minutes}</Minutes>
            <Driver><Name>Player</Name><isPlayer>1</isPlayer><VehFile>{carAssetId}.VEH</VehFile>
            <VehName>Series Car</VehName><CarClass>GT3</CarClass><Laps>1</Laps>
            <Lap num="1" et="0">1:30.0000</Lap><Position>{classPosition}</Position>
            <ClassPosition>{classPosition}</ClassPosition><FinishStatus>{finishStatus}</FinishStatus></Driver>
            <Driver><Name>Other</Name><isPlayer>0</isPlayer><Laps>0</Laps></Driver>
            <Stream></Stream></{sessionTag}>
            </RaceResults></rFactorXML>
            """;
    }

    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => Task.CompletedTask;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
