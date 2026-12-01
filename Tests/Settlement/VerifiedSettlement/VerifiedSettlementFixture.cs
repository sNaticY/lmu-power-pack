using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Tests.Settlement.Facts;
using LMUPowerPack.Tests.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

/// <summary>
/// Offline end-to-end fixture for production verified settlement. It uses the real entry/run/review/
/// finality services with a fake bridge; no LMU process, network, settings mutation or default path.
/// </summary>
internal sealed class VerifiedSettlementFixture : IDisposable
{
    internal const string RulesVersion = "rules-v0.5";
    internal const string TrackData = FactsTestData.TrackData;

    internal static readonly CareerId Career = new("verified-career");
    internal static readonly EventId Event = new("verified-event");
    internal static readonly StageId Stage = new("verified-stage");
    internal static readonly StableGoalId FinishGoal = new("verified-goal-finish");
    internal static readonly StableGoalId PodiumGoal = new("verified-goal-podium");
    internal static readonly StableGoalId WinGoal = new("verified-goal-win");
    internal static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    internal static EventDefinition Definition => new(
        Event, "Verified Settlement Event", EventType.Single, LicenseGrade.R, 0, [],
        OwnershipRequirements.None,
        [new StageDefinition(Stage, "Monza Round",
            [
                new(FinishGoal, "Finish", 1, GoalPredicate.Finished()),
                new(PodiumGoal, "Podium", 1, GoalPredicate.ClassPositionAtMost(3)),
                new(WinGoal, "Win", 1, GoalPredicate.ClassPositionAtMost(1))
            ])
        {
            RaceInfo = new("Monza", "Race", 10)
        }],
        []);

    internal static string QualifyingXml(string finish = "Finished Normally", int classPosition = 2) =>
        Document("Qualify1", 5, classPosition, finish);

    internal static string RaceXml(string finish = "Finished Normally", int classPosition = 1, int laps = 1,
        int minutes = 10) =>
        Document("Race", minutes, classPosition, finish, laps: laps);

    internal static string Document(string sessionTag, int minutes, int classPosition = 1,
        string finishStatus = "Finished Normally", string? carClass = "GT3", int laps = 1,
        string vehicleFile = "car-1.VEH", string vehicleName = "Car", string player = "Player",
        string trackVenue = "Test Venue")
    {
        var carClassXml = carClass is null ? "" : $"<CarClass>{carClass}</CarClass>";
        var lapXml = string.Concat(Enumerable.Range(0, laps).Select(i =>
            $"<Lap num=\"{i + 1}\" et=\"{i * 60}.0\">50.0000</Lap>"));
        return $"""
            <rFactorXML><RaceResults><TrackVenue>{trackVenue}</TrackVenue><TrackEvent>Test Event</TrackEvent>
            <TrackData>{TrackData}</TrackData>
            <{sessionTag}><Minutes>{minutes}</Minutes>
            <Driver><Name>{player}</Name><isPlayer>1</isPlayer><VehFile>{vehicleFile}</VehFile>
            <VehName>{vehicleName}</VehName>{carClassXml}<Laps>{laps}</Laps>{lapXml}
            <Position>{classPosition}</Position><ClassPosition>{classPosition}</ClassPosition>
            <FinishStatus>{finishStatus}</FinishStatus></Driver>
            <Driver><Name>Other</Name><isPlayer>0</isPlayer><Laps>0</Laps></Driver>
            <Stream></Stream></{sessionTag}>
            </RaceResults></rFactorXML>
            """;
    }

    private sealed class Bridge(string directory, Func<SessionKind, string> xmlFor,
        long? nativeId = null, bool interruptRace = false) : ILmuBridge
    {
        public string SimulatorId => "LMU";

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new LmuSimulatorStatus(true, "verified fixture"));

        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(name => new LmuSettingCheck(name, "same", "same", LmuCheckStatus.Verified)).ToArray(),
                ["Test Venue"], nativeId, nativeId is null ? null
                    : new LmuNativeLoadWindow(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1))));

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
            CancellationToken ct)
        {
            if (interruptRace && expectation.Kind == SessionKind.Race) throw new OperationCanceledException();
            var xml = xmlFor(expectation.Kind);
            if (nativeId is not null)
            {
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                doc.Root!.Element("RaceResults")!.AddFirst(new System.Xml.Linq.XElement("TimeString", DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
                xml = doc.ToString();
            }
            var path = Path.Combine(directory, $"{expectation.Kind}-{Guid.NewGuid():N}.xml");
            await File.WriteAllTextAsync(path, xml, new UTF8Encoding(false), ct);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return new LmuCollectedSession(nativeId is null ? new LmuSessionResult(1, false, 0, [])
                    : LmuRaceResultMapper.ToSessionResult(LmuResultParser.Parse(xml)), [],
                new LmuEvidenceFile(path, bytes.Length, File.GetLastWriteTimeUtc(path),
                    Convert.ToHexString(SHA256.HashData(bytes)), "1.4000",
                     expectation.Kind == SessionKind.Qualifying ? "Qualify1" : "Race",
                     nativeId is null ? Now : LmuResultParser.Parse(xml).Timestamp, nativeId));
        }
    }

    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => Task.CompletedTask;
    }

    internal string Root { get; }
    internal OfficialCareerStore Store { get; }
    internal LmuEvidenceStore Evidence { get; }
    internal OfficialFinalityService Finality { get; }
    internal OfficialSettlementService Settlement { get; }
    internal OfficialQualifyingEndService QualifyingEnd { get; }
    internal OfficialAttemptBinding Binding { get; }
    internal string SaveRoot { get; }
    internal string InstallDirectory { get; }
    internal string ResultsRoot { get; }
    internal SessionId QualifyingSession { get; }
    internal SessionId RaceSession { get; }
    internal OfficialRunService? Runs { get; private init; }

    private VerifiedSettlementFixture(string root, OfficialCareerStore store, LmuEvidenceStore evidence,
        OfficialFinalityService finality, OfficialSettlementService settlement,
        OfficialQualifyingEndService qualifyingEnd, OfficialAttemptBinding binding, string saveRoot,
        string installDirectory, string resultsRoot)
    {
        Root = root;
        Store = store;
        Evidence = evidence;
        Finality = finality;
        Settlement = settlement;
        QualifyingEnd = qualifyingEnd;
        Binding = binding;
        SaveRoot = saveRoot;
        InstallDirectory = installDirectory;
        ResultsRoot = resultsRoot;
        QualifyingSession = binding.Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
        RaceSession = binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
    }

    internal string SnapshotPath => Store.SnapshotPath(Career);

    internal static async Task<VerifiedSettlementFixture> CreateAsync(string root,
        Func<SessionKind, string>? xmlFor = null, bool beginEntry = true,
        Func<string, OfficialCareerStore>? storeFactory = null, EventDefinition? definition = null,
        long? nativeSessionId = null, bool interruptRace = false, bool? privateQualifying = null)
    {
        Directory.CreateDirectory(root);
        var store = storeFactory?.Invoke(root) ?? new OfficialCareerStore(root);
        var evidence = new LmuEvidenceStore(root);
        var runs = new LmuRunStore(root);
        var settings = new LmuSettingsStore(root);
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        var resultsRoot = LmuResultWatcher.ResultsDirectoryFor(install);
        Directory.CreateDirectory(resultsRoot);
        var saveRoot = Path.Combine(root, "saves");
        Directory.CreateDirectory(Path.Combine(saveRoot, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saveRoot, "Backup Saves"));

        await store.CreateAsync(Career, Ownership.Empty);
        var entry = new OfficialEntryService(store, new ContentCatalog([definition ?? Definition]), () => Now);
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(
            Career, Event, [SessionKind.Qualifying, SessionKind.Race], RulesVersion, 0));
        if (!beginEntry)
            return new(root, store, evidence, new OfficialFinalityService(store, evidence, () => Now.AddMinutes(8)),
                new OfficialSettlementService(store, evidence, () => Now.AddMinutes(10)),
                new OfficialQualifyingEndService(store, evidence, () => Now.AddMinutes(5)),
                bound.Binding, saveRoot, install, LmuResultWatcher.ResultsDirectoryFor(install));

        var layout = new OfficialLayoutMapping("monza-gp", 3, "test-source",
            LMUPowerPack.Settlement.RealFacts.RealFactsVersions.ReaderVersion, TrackData, "monza");
        var control = new OfficialExecutionControl(saveRoot, "mapping-v1", "freeze-v1",
            [
                new(SessionKind.Qualifying, "MONZAWEC", "Car", 5),
                new(SessionKind.Race, "MONZAWEC", "Car", 10)
            ], "Player", "car-1.VEH", layout);
        var request = new LmuWeekendSetupRequest("season", "track-1", "car-1", "GT3", ["GT3"], 20, 95,
            [
                LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(5)),
                LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))
            ], 1) { Rules = privateQualifying is { } solo ? new LmuRaceRules(1, 1, solo, 4) : null };
        var bridge = new Bridge(root, xmlFor ?? (kind => kind == SessionKind.Qualifying
            ? QualifyingXml() : RaceXml()), nativeSessionId, interruptRace);
        var coordinator = new LmuAutomationCoordinator(bridge, new Launcher(), settings, runs, evidence);
        var runService = new OfficialRunService(store, coordinator, runs, () => Now.AddMinutes(1));
        var current = (await store.LoadAsync(Career))!;
        await runService.StartEligibleAsync(Career, bound.Binding.AttemptId, request, control, false,
            current.Revision);
        var afterRun = (await store.LoadAsync(Career))!;
        Assert.NotNull(afterRun.ActiveExecution);
        Assert.Equal(interruptRace ? 1 : 2, afterRun.Reviews.Length);
        return new(root, store, evidence, new OfficialFinalityService(store, evidence, () => Now.AddMinutes(8)),
            new OfficialSettlementService(store, evidence, () => Now.AddMinutes(10)),
            new OfficialQualifyingEndService(store, evidence, () => Now.AddMinutes(5)),
            bound.Binding, saveRoot, install, LmuResultWatcher.ResultsDirectoryFor(install)) { Runs = runService };
    }

    internal async Task<OfficialQualifyingEndResult> RecordQualifyingEndAsync()
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        var execution = snapshot.ActiveExecution
            ?? throw new InvalidOperationException("compat execution missing");
        var raceSession = Binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
        var started = new DateTimeOffset(execution.RequestedAtUtc);
        var context = new QToRaceLifecycleContext(Career, Binding.AttemptId, QualifyingSession,
            raceSession, execution.RunId, execution.Eligibility!.Fingerprint, started);
        var proof = QToRaceLifecycleEvaluator.Evaluate(
            [
                new LmuSessionLifecycleObservation(LmuSessionPhase.Qualifying, "test-q",
                    started.AddMinutes(1), "test-lifecycle", LmuLifecycleDigest.Of("test-q")),
                new LmuSessionLifecycleObservation(LmuSessionPhase.Race, "test-r",
                    started.AddMinutes(5), "test-lifecycle", LmuLifecycleDigest.Of("test-r"))
            ], context);
        Assert.Equal(QToRaceLifecycleState.Observed, proof.State);
        return await QualifyingEnd.RecordQualifyingEndAsync(Career, Binding.AttemptId, QualifyingSession,
            Guid.NewGuid(), snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, proof));
    }

    internal async Task<OfficialSettlementResult> SettleQualifyingAsync(Guid? requestId = null)
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        return await Settlement.SettleAsync(Career, Binding.AttemptId, QualifyingSession,
            requestId ?? Guid.NewGuid(), snapshot.Revision);
    }

    internal async Task<OfficialSettlementResult> SettleRaceAsync(Guid? requestId = null)
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        return await Settlement.SettleAsync(Career, Binding.AttemptId, RaceSession,
            requestId ?? Guid.NewGuid(), snapshot.Revision);
    }

    internal async Task<OfficialNormalFinalityResult> AssessRaceFinalityAsync()
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        return await Finality.AssessNormalFinalityAsync(Career, Binding.AttemptId, RaceSession,
            Guid.NewGuid(), snapshot.Revision);
    }

    internal async Task<OfficialSaveDecisionResult> DecideFinalDnfAsync(SessionKind kind)
    {
        var snapshot = (await Store.LoadAsync(Career))!;
        var refresh = await Finality.RefreshSavesAsync(Career, Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions.Single(s => s.Kind == kind);
        return await Finality.DecideSaveAsync(Career, Binding.AttemptId, session.SessionId, Guid.NewGuid(),
            refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.FinalDnf, "verified fixture DNF");
    }

    internal async Task WriteSaveAsync(string name, double sessionElapsedTime = 100)
    {
        var path = Path.Combine(SaveRoot, "Race Weekend Saves", name);
        var json = LmuSaveTestData.InnerJson(sessionFinished: false, sessionET: sessionElapsedTime,
            scene: "MONZAWEC", vehicle: "Car", raceTime: 10, qualifyingLength: 5);
        await File.WriteAllBytesAsync(path, LmuSaveTestData.Envelope(json));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    internal async Task WriteResultAsync(string name, string xml)
    {
        var path = Path.Combine(ResultsRoot, name);
        await File.WriteAllTextAsync(path, xml, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    internal async Task<(OfficialResumeBranchRecord Branch, OfficialNormalFinalityResult? Finality)>
        CreateResumeBranchAsync(SessionKind kind = SessionKind.Race, string? childXml = null,
            bool assessFinality = true)
    {
        await WriteSaveAsync("mid-race.json");
        var snapshot = (await Store.LoadAsync(Career))!;
        var refresh = await Finality.RefreshSavesAsync(Career, Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions.Single(s => s.Kind == kind);
        Assert.True(session.CanSaveProgress, session.Reason);
        var pause = await Finality.DecideSaveAsync(Career, Binding.AttemptId, session.SessionId,
            Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause before resume");
        Assert.Equal(OfficialFinalityStatus.Applied, pause.Status);
        var observation = await Finality.BeginResumeObservationAsync(Career, Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), pause.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, observation.Status);
        await WriteResultAsync("resume-finish.xml", childXml ?? (kind == SessionKind.Qualifying
            ? Document("Qualify1", 5, 2, laps: 2)
            : VerifiedSettlementFixture.RaceXml(laps: 2)));
        var capture = await Finality.CaptureResumeEvidenceAsync(Career, Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);
        Assert.True(capture.SafetyFactsReady, capture.Reason);
        OfficialNormalFinalityResult? finality = null;
        if (assessFinality && kind == SessionKind.Race)
        {
            finality = await Finality.AssessNormalFinalityAsync(Career, Binding.AttemptId,
                session.SessionId, Guid.NewGuid(), capture.Revision);
            Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
            Assert.True(finality.FromResumeBranch);
        }
        return (Assert.Single((await Store.LoadAsync(Career))!.Finality!.Branches
            .Where(b => b.SessionId == session.SessionId && b.Kind == kind)), finality);
    }

    internal async Task<OfficialCareerSnapshot> LoadAsync() => (await Store.LoadAsync(Career))!;

    internal async Task<byte[]> SnapshotBytesAsync() => await File.ReadAllBytesAsync(SnapshotPath);

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
