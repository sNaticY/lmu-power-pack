using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

/// <summary>
/// Characterizes the current coordinator behavior around a collected DNF candidate and a later
/// finish XML for the same session. These tests intentionally do not settle, award, or claim a
/// final result: a DNF remains a review candidate.
/// </summary>
public sealed class LmuSaveResumeCoordinatorCharacterizationTests : IDisposable
{
    private const string DnfXml = """
        <rFactorXML version="1.0">
        <RaceResults>
        <TimeString>2026/10/19 22:47:14</TimeString>
        <TrackVenue>Bahrain International Circuit</TrackVenue>
        <TrackEvent>8 Hours of Bahrain</TrackEvent>
        <GameVersion>1.4200</GameVersion>
        <Race>
        <Minutes>20</Minutes>
        <Driver>
        <Name>Alex Racer</Name>
        <isPlayer>1</isPlayer>
        <VehFile>63_25_IRON3E8BB8AD.VEH</VehFile>
        <VehName>Iron Lynx #63</VehName>
        <CarClass>GT3</CarClass>
        <CarType>Mercedes-AMG LMGT3</CarType>
        <Position>1</Position>
        <ClassPosition>1</ClassPosition>
        <FinishStatus>DNF</FinishStatus>
        <Laps>1</Laps>
        <Pitstops>1</Pitstops>
        <Lap num="1" et="68.9">162.242</Lap>
        </Driver>
        </Race>
        </RaceResults>
        </rFactorXML>
        """;

    private const string FinishXml = """
        <rFactorXML version="1.0">
        <RaceResults>
        <TimeString>2026/10/19 22:59:43</TimeString>
        <TrackVenue>Bahrain International Circuit</TrackVenue>
        <TrackEvent>8 Hours of Bahrain</TrackEvent>
        <GameVersion>1.4200</GameVersion>
        <Race>
        <Minutes>20</Minutes>
        <Driver>
        <Name>Alex Racer</Name>
        <isPlayer>1</isPlayer>
        <VehFile>63_25_IRON3E8BB8AD.VEH</VehFile>
        <VehName>Iron Lynx #63</VehName>
        <CarClass>GT3</CarClass>
        <CarType>Mercedes-AMG LMGT3</CarType>
        <Position>1</Position>
        <ClassPosition>1</ClassPosition>
        <FinishStatus>Finished Normally</FinishStatus>
        <Laps>10</Laps>
        <Pitstops>2</Pitstops>
        <Lap num="1" et="68.9">162.242</Lap>
        <Lap num="2" et="200.1">118.563</Lap>
        <Lap num="3" et="318.7">133.173</Lap>
        <Lap num="4" et="451.9">118.268</Lap>
        <Lap num="5" et="570.2">117.776</Lap>
        <Lap num="6" et="687.9">116.320</Lap>
        <Lap num="7" et="804.2">116.500</Lap>
        <Lap num="8" et="920.7">116.800</Lap>
        <Lap num="9" et="1037.5">117.000</Lap>
        <Lap num="10" et="1154.5">117.200</Lap>
        </Driver>
        </Race>
        </RaceResults>
        </rFactorXML>
        """;

    private readonly string _dir;
    private readonly string _resultsRoot;

    public LmuSaveResumeCoordinatorCharacterizationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "opencode", "lmu-save-resume-characterization", Guid.NewGuid().ToString("N"));
        _resultsRoot = Path.Combine(_dir, "install", "UserData", "Log", "Results");
        Directory.CreateDirectory(_resultsRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task DnfCandidateStaysPendingReviewAndRestartResumeIsRefusedWithoutAwaitOrSetup()
    {
        var (coordinator, bridge, _, runStore, evidenceStore, settingsStore) = await CreateHarnessAsync();
        var source = WriteFile(_dir, "dnf-source.xml", DnfXml, DateTime.UtcNow);
        bridge.Await = (_, _) => Task.FromResult(Collected(source, dnf: true));

        var initial = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.PendingReview, initial.Status);
        Assert.Single(initial.Sessions);
        var originalSession = initial.Sessions[0];
        Assert.True(originalSession.Result!.DidNotFinish);
        var archivedPath = originalSession.Evidence!.ArchivedPath;
        var archivedBytes = File.ReadAllBytes(archivedPath);
        var finishPath = WriteResultFile(
            "2026_10_19_22_59_43-08R1.xml",
            FinishXml,
            initial.NotBeforeUtc.ToLocalTime().AddMinutes(1));
        var finishBytes = File.ReadAllBytes(finishPath);

        // ResumeCoreAsync permits only AwaitingResult/Interrupted. PendingReview is terminal:
        // this asserts refusal, not the collected-session skip branch.
        var restartBridge = new FakeBridge();
        var restarted = new LmuAutomationCoordinator(
            restartBridge, new FakeLauncher(), settingsStore, runStore, evidenceStore, TimeSpan.FromSeconds(1));

        await restarted.InitializeAsync();
        var ex = await Assert.ThrowsAsync<LmuAutomationException>(() => restarted.ResumeMonitoringAsync());

        Assert.Contains("Cannot resume a run in state 'PendingReview'", ex.Message);
        Assert.Equal(0, restartBridge.SetupCalls);
        Assert.Equal(0, restartBridge.AwaitCalls);

        var persisted = await runStore.LoadAsync();
        Assert.NotNull(persisted);
        Assert.Equal(LmuRunStatus.PendingReview, persisted!.Status);
        Assert.Single(persisted.Sessions);
        Assert.True(persisted.Sessions[0].Result!.DidNotFinish);
        Assert.Equal(archivedPath, persisted.Sessions[0].Evidence!.ArchivedPath);
        Assert.Equal(archivedBytes, File.ReadAllBytes(archivedPath));
        Assert.Equal(finishBytes, File.ReadAllBytes(finishPath));

        var archivedFiles = Directory.GetFiles(Path.Combine(evidenceStore.EvidenceDirectory, initial.RunId), "*.xml");
        Assert.Single(archivedFiles);
        Assert.Equal(archivedBytes, File.ReadAllBytes(archivedFiles[0]));
    }

    [Fact]
    public async Task ResumeSkipsCollectedDnfAndOnlyAwaitsTheLaterUncollectedSession()
    {
        var (coordinator, bridge, _, runStore, evidenceStore, settingsStore) = await CreateHarnessAsync();
        var qualifyingXml = DnfXml.Replace("<Race>", "<Qualify>").Replace("</Race>", "</Qualify>");
        var qualifyingSource = WriteFile(_dir, "qualifying-dnf-source.xml", qualifyingXml, DateTime.UtcNow);
        var raceSource = WriteFile(_dir, "race-finish-source.xml", FinishXml, DateTime.UtcNow);
        var raceAwaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Await = async (expectation, ct) =>
        {
            if (expectation.Kind == SessionKind.Qualifying)
                return Collected(qualifyingSource, dnf: true, sessionTag: "Qualify");

            if (expectation.Kind == SessionKind.Race)
            {
                raceAwaitStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new OperationCanceledException(ct);
            }

            throw new InvalidOperationException($"Unexpected session {expectation.Kind}");
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var startTask = coordinator.StartAsync(TwoSessionRequest(), launchIfNotRunning: false, cts.Token);
        try
        {
            await raceAwaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!startTask.IsCompleted)
                cts.Cancel();
        }

        var interrupted = await startTask;
        Assert.Equal(LmuRunStatus.Interrupted, interrupted.Status);
        var qualifyingSession = Assert.Single(interrupted.Sessions, session => session.Kind == SessionKind.Qualifying);
        Assert.Equal(LmuRunSessionStatus.Collected, qualifyingSession.Status);
        Assert.True(qualifyingSession.Result!.DidNotFinish);
        Assert.Single(interrupted.Sessions); // the later Race request was not collected yet
        Assert.Contains(interrupted.Request.Sessions, session => session.Kind == SessionKind.Race);
        var originalBytes = File.ReadAllBytes(qualifyingSession.Evidence!.ArchivedPath);

        // Real interrupted path: qualifying was collected as a DNF candidate, then the later Race
        // Await was cancelled. Resume must skip qualifying and only await the Race session.
        var restartBridge = new FakeBridge();
        restartBridge.Await = (expectation, _) => expectation.Kind == SessionKind.Race
            ? Task.FromResult(Collected(raceSource, dnf: false, sessionTag: "Race"))
            : throw new InvalidOperationException("Collected qualifying session must not be awaited again.");

        var restarted = new LmuAutomationCoordinator(
            restartBridge, new FakeLauncher(), settingsStore, runStore, evidenceStore, TimeSpan.FromSeconds(1));

        await restarted.InitializeAsync();
        Assert.Equal(LmuRunStatus.Interrupted, (await runStore.LoadAsync())!.Status);
        var resumed = await restarted.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.PendingReview, resumed.Status);
        Assert.Equal(0, restartBridge.SetupCalls);
        Assert.Equal(1, restartBridge.AwaitCalls);
        Assert.Equal(SessionKind.Race, restartBridge.LastExpectation!.Kind);
        var resumedQualifying = Assert.Single(resumed.Sessions, session => session.Kind == SessionKind.Qualifying);
        Assert.True(resumedQualifying.Result!.DidNotFinish);
        Assert.Equal(qualifyingSession.Evidence.ArchivedPath, resumedQualifying.Evidence!.ArchivedPath);
        Assert.Equal(originalBytes, File.ReadAllBytes(resumedQualifying.Evidence!.ArchivedPath));
        var resumedRace = Assert.Single(resumed.Sessions, session => session.Kind == SessionKind.Race);
        Assert.Equal(LmuRunSessionStatus.Collected, resumedRace.Status);
        Assert.False(resumedRace.Result!.DidNotFinish);
    }

    private async Task<(LmuAutomationCoordinator Coordinator, FakeBridge Bridge, FakeLauncher Launcher,
        LmuRunStore RunStore, LmuEvidenceStore EvidenceStore, LmuSettingsStore SettingsStore)> CreateHarnessAsync()
    {
        var bridge = new FakeBridge();
        var launcher = new FakeLauncher();
        var runStore = new LmuRunStore(_dir);
        var evidenceStore = new LmuEvidenceStore(_dir);
        var settingsStore = new LmuSettingsStore(_dir);
        var installDir = Path.Combine(_dir, "install");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "LeMansUltimate.exe"), "fake");
        await settingsStore.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = installDir });

        var coordinator = new LmuAutomationCoordinator(
            bridge, launcher, settingsStore, runStore, evidenceStore, TimeSpan.FromSeconds(1));
        return (coordinator, bridge, launcher, runStore, evidenceStore, settingsStore);
    }

    private static LmuWeekendSetupRequest Request() => new(
        "wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95,
        [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))]);

    private static LmuWeekendSetupRequest TwoSessionRequest() => new(
        "wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95,
        [
            LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(5)),
            LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10)),
        ]);

    private LmuCollectedSession Collected(string sourcePath, bool dnf, string sessionTag = "Race")
    {
        var bytes = File.ReadAllBytes(sourcePath);
        var evidence = new LmuEvidenceFile(
            sourcePath, bytes.LongLength, File.GetLastWriteTimeUtc(sourcePath),
            Convert.ToHexString(SHA256.HashData(bytes)), "1.4200", sessionTag,
            new DateTime(2026, 10, 19, 22, 47, 14));
        var result = new LmuSessionResult(1, dnf, dnf ? 14 : 0, []);
        var checks = new List<LmuSettingCheck>
        {
            new("Track", "8 Hours of Bahrain", "8 Hours of Bahrain", LmuCheckStatus.Verified),
            new("Car", "car-1", "car-1", LmuCheckStatus.Verified),
            new("Session", "Race", "Race", LmuCheckStatus.Verified),
            new("Length", "10 min", "10 min", LmuCheckStatus.Verified),
        };
        return new LmuCollectedSession(result, checks, evidence);
    }

    private string WriteResultFile(string fileName, string xml, DateTime lastWriteTime)
    {
        var path = Path.Combine(_resultsRoot, fileName);
        File.WriteAllText(path, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTime(path, lastWriteTime);
        return path;
    }

    private static string WriteFile(string directory, string fileName, string contents, DateTime lastWriteTime)
    {
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTime(path, lastWriteTime);
        return path;
    }

    private sealed class FakeBridge : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public int SetupCalls { get; private set; }
        public int AwaitCalls { get; private set; }
        public LmuSessionExpectation? LastExpectation { get; private set; }

        public Func<LmuSessionExpectation, CancellationToken, Task<LmuCollectedSession>> Await { get; set; } =
            (_, _) => throw new InvalidOperationException("Await not configured");

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new LmuSimulatorStatus(true, "ok"));

        public async Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct)
        {
            SetupCalls++;
            await Task.Yield();
            return OkReport();
        }

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct)
        {
            AwaitCalls++;
            LastExpectation = expectation;
            return await Await(expectation, ct);
        }

        private static LmuWeekendSetupReport OkReport() => new(
            Ok: true,
            Steps: [new LmuSetupStep("Setup", true, "HTTP 200")],
            Checks:
            [
                new LmuSettingCheck("Season", "wec2025", "wec2025", LmuCheckStatus.Verified),
                new LmuSettingCheck("Track", "8 Hours of Bahrain", "8 Hours of Bahrain", LmuCheckStatus.Verified),
                new LmuSettingCheck("Car", "car-1", "car-1", LmuCheckStatus.Verified),
                new LmuSettingCheck("Length", "10 min", "10 min", LmuCheckStatus.Verified),
                new LmuSettingCheck("Sessions", "RACE", "RACE", LmuCheckStatus.Verified),
                new LmuSettingCheck("AI difficulty", "95%", "95%", LmuCheckStatus.Verified),
            ],
            ResolvedTrackNames: ["8 Hours of Bahrain"]);
    }

    private sealed class FakeLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "steam://rungameid/2399420";
        public List<string> LaunchCalls { get; } = new();

        public string? ResolveExecutablePath(string directory)
        {
            var executable = Path.Combine(directory, "LeMansUltimate.exe");
            return File.Exists(executable) ? executable : null;
        }

        public Task LaunchAsync(string installDirectory, CancellationToken ct)
        {
            LaunchCalls.Add(installDirectory);
            return Task.CompletedTask;
        }
    }
}
