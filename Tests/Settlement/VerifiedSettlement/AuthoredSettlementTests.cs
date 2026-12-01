using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

/// <summary>
/// Uses the authored Monza/Mustang test profile (LMGT3 native request, GT3 observed
/// result class) through the real entry/run/review/finality/settlement services with a fake bridge.
/// The reviewed TrackData is test-local; no path or class is guessed.
/// </summary>
public sealed class AuthoredSettlementTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly CareerId Career = new("authored-test-career");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "authored-test-settlement", Guid.NewGuid().ToString("N"));

    private static string Document(string sessionTag, int minutes, int classPosition)
    {
        var car = TestEventContent.CarAssetId;
        return $"""
            <rFactorXML><RaceResults><TrackVenue>Autodromo Nazionale Monza</TrackVenue>
            <TrackEvent>Autodromo Nazionale Monza</TrackEvent><TrackData>{FactsTestData.TrackData}</TrackData>
            <{sessionTag}><Minutes>{minutes}</Minutes>
            <Driver><Name>Player</Name><isPlayer>1</isPlayer><VehFile>{car}.VEH</VehFile>
            <VehName>Ford Mustang LMGT3</VehName><CarClass>GT3</CarClass><Laps>1</Laps>
            <Lap num="1" et="0">1:30.0000</Lap><Position>{classPosition}</Position>
            <ClassPosition>{classPosition}</ClassPosition><FinishStatus>Finished Normally</FinishStatus></Driver>
            <Driver><Name>Other</Name><isPlayer>0</isPlayer><Laps>0</Laps></Driver>
            <Stream></Stream></{sessionTag}>
            </RaceResults></rFactorXML>
            """;
    }

    private sealed class Bridge : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new LmuSimulatorStatus(true, "authored fixture"));
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(),
                ["Autodromo Nazionale Monza"]));
        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
            CancellationToken ct)
        {
            var xml = expectation.Kind == SessionKind.Qualifying
                ? Document("Qualify1", 5, 2)
                : Document("Race", 3, 2);
            var path = Path.Combine(Path.GetDirectoryName(_fixturePath)!, $"{expectation.Kind}-{Guid.NewGuid():N}.xml");
            await File.WriteAllTextAsync(path, xml, new UTF8Encoding(false), ct);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return new LmuCollectedSession(new LmuSessionResult(2, false, 0, []), [],
                new LmuEvidenceFile(path, bytes.Length, File.GetLastWriteTimeUtc(path),
                    Convert.ToHexString(SHA256.HashData(bytes)), "1.4000",
                    expectation.Kind == SessionKind.Qualifying ? "Qualify1" : "Race", Now));
        }

        private readonly string _fixturePath;
        internal Bridge(string fixturePath) => _fixturePath = fixturePath;
    }

    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Actual_LMGT3_profile_maps_to_observed_GT3_through_Q_then_Race_settlement()
    {
        Directory.CreateDirectory(_root);
        var store = new OfficialCareerStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var runs = new LmuRunStore(_root);
        var settings = new LmuSettingsStore(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        Directory.CreateDirectory(LmuResultWatcher.ResultsDirectoryFor(install));
        var saveRoot = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saveRoot, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saveRoot, "Backup Saves"));

        var content = TestEventContent.Content;
        var ownership = Ownership.Of(
            cars: [content.Execution.CarAssetId],
            tracks: [content.Execution.TrackAssetId],
            seasons: [content.Execution.Season]);
        await store.CreateAsync(Career, ownership);
        var entry = new OfficialEntryService(store, content.Catalog, () => Now);
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(Career,
            content.Definition.Id, [SessionKind.Qualifying, SessionKind.Race],
            content.RulesVersion, 0));
        Assert.Equal(1, bound.Binding.Content.PredicateVersion);
        Assert.Equal("LMGT3", content.Execution.CarClass);
        Assert.Equal(SessionKind.Qualifying, bound.Binding.Sessions[0].Kind);
        Assert.Equal(SessionKind.Race, bound.Binding.Sessions[1].Kind);

        var reviewed = new ReviewedMapping(content.Execution.TrackAssetId,
            content.Execution.CarAssetId, FactsTestData.TrackData, "TEST_REVIEWED_SCENE",
            content.Execution.CarAssetId + ".VEH", "explicit isolated reviewed mapping");
        var mapping = content.ResolveExecutionMapping(reviewed);
        Assert.True(mapping.IsReady);
        var control = new OfficialExecutionControl(saveRoot, "test-mapping-v1",
            "test-freeze-v1",
            [
                new(SessionKind.Qualifying, "TEST_REVIEWED_SCENE", "Ford Mustang LMGT3", 5),
                new(SessionKind.Race, "TEST_REVIEWED_SCENE", "Ford Mustang LMGT3", 3)
            ], "Player", content.Execution.CarAssetId + ".VEH", mapping.Layout);
        var request = content.Execution.ToWeekendSetupRequest();
        var coordinator = new LmuAutomationCoordinator(
            new Bridge(Path.Combine(_root, "fixture.xml")), new Launcher(), settings, runs, evidence);
        var runService = new OfficialRunService(store, coordinator, runs, () => Now.AddMinutes(1));
        var current = (await store.LoadAsync(Career))!;
        await runService.StartEligibleAsync(Career, bound.Binding.AttemptId, request, control, false,
            current.Revision);

        var afterRun = (await store.LoadAsync(Career))!;
        Assert.Equal(2, afterRun.Reviews.Length);
        var qSession = bound.Binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
        var rSession = bound.Binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;

        var qualifyingEnd = new OfficialQualifyingEndService(store, evidence, () => Now.AddMinutes(5));
        var run = afterRun.ActiveExecution
            ?? throw new InvalidOperationException("authored execution missing");
        var started = new DateTimeOffset(run.RequestedAtUtc);
        var lifecycleContext = new LMUPowerPack.Lmu.Lifecycle.QToRaceLifecycleContext(
            Career, bound.Binding.AttemptId, qSession, rSession, run.RunId,
            run.Eligibility!.Fingerprint, started);
        var qEndProof = LMUPowerPack.Lmu.Lifecycle.QToRaceLifecycleEvaluator.Evaluate(
            [
                new LMUPowerPack.Lmu.Lifecycle.LmuSessionLifecycleObservation(
                    LMUPowerPack.Lmu.Lifecycle.LmuSessionPhase.Qualifying, "test-q",
                    started.AddMinutes(1), "test-lifecycle",
                    LMUPowerPack.Lmu.Lifecycle.LmuLifecycleDigest.Of("test-q")),
                new LMUPowerPack.Lmu.Lifecycle.LmuSessionLifecycleObservation(
                    LMUPowerPack.Lmu.Lifecycle.LmuSessionPhase.Race, "test-r",
                    started.AddMinutes(5), "test-lifecycle",
                    LMUPowerPack.Lmu.Lifecycle.LmuLifecycleDigest.Of("test-r"))
            ], lifecycleContext);
        var qEnd = await qualifyingEnd.RecordQualifyingEndAsync(Career, bound.Binding.AttemptId, qSession,
            Guid.NewGuid(), afterRun.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, qEndProof));
        Assert.True(qEnd.Status == OfficialQualifyingEndStatus.Applied, qEnd.Reason);

        var settlement = new OfficialSettlementService(store, evidence, () => Now.AddMinutes(10));
        var q = await settlement.SettleAsync(Career, bound.Binding.AttemptId, qSession, Guid.NewGuid(),
            (await store.LoadAsync(Career))!.Revision);
        Assert.True(q.Status == OfficialSettlementStatus.Applied, q.Reason);

        var finality = new LMUPowerPack.Settlement.Finality.OfficialFinalityService(store, evidence,
            () => Now.AddMinutes(8));
        var raceFinality = await finality.AssessNormalFinalityAsync(Career, bound.Binding.AttemptId,
            rSession, Guid.NewGuid(), (await store.LoadAsync(Career))!.Revision);
        Assert.True(raceFinality.Status == LMUPowerPack.Settlement.Finality.OfficialFinalityStatus.Applied,
            raceFinality.Reason);
        Assert.True(raceFinality.SafetyFactsReady);
        var race = await settlement.SettleAsync(Career, bound.Binding.AttemptId, rSession, Guid.NewGuid(),
            (await store.LoadAsync(Career))!.Revision);
        Assert.True(race.Status == OfficialSettlementStatus.Applied, race.Reason);
        Assert.Equal(ResultState.Finished, race.Result);
        Assert.Equal(2, race.GoalsMet.Length);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
