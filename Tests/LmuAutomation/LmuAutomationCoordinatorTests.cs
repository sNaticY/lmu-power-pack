using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

public sealed class LmuAutomationCoordinatorTests : IDisposable
{
    private const string ValidXml = """
        <rFactorXML version="1.0">
        <RaceResults>
        <TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue>
        <TrackEvent>8 Hours of Bahrain</TrackEvent>
        <GameVersion>1.4000</GameVersion>
        <Race>
        <Minutes>10</Minutes>
        <Driver>
        <Name>Sample Driver</Name>
        <isPlayer>1</isPlayer>
        <VehFile>63_25_IRON3E8BB8AD.VEH</VehFile>
        <VehName>Iron Lynx #63</VehName>
        <CarClass>GT3</CarClass>
        <CarType>Mercedes-AMG LMGT3</CarType>
        <Position>1</Position>
        <ClassPosition>1</ClassPosition>
        <FinishStatus>Finished Normally</FinishStatus>
        <Laps>1</Laps>
        <Pitstops>0</Pitstops>
        </Driver>
        </Race>
        </RaceResults>
        </rFactorXML>
        """;

    private readonly string _dir;

    public LmuAutomationCoordinatorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lmu-coord-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBridge : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public int SetupCalls { get; private set; }
        public int AwaitCalls { get; private set; }
        public LmuSessionExpectation? LastExpectation { get; private set; }

        public Func<CancellationToken, Task<LmuSimulatorStatus>> Probe { get; set; } =
            _ => Task.FromResult(new LmuSimulatorStatus(true, "ok"));

        public Func<LmuWeekendSetupRequest, CancellationToken, Task<LmuWeekendSetupReport>> Setup { get; set; } =
            (_, _) => Task.FromResult(OkReport());

        public Func<LmuSessionExpectation, CancellationToken, Task<LmuCollectedSession>> Await { get; set; } =
            (_, _) => throw new InvalidOperationException("Await not configured");

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) => Probe(ct);

        public async Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct)
        {
            SetupCalls++;
            return await Setup(request, ct);
        }

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct)
        {
            AwaitCalls++;
            LastExpectation = expectation;
            return await Await(expectation, ct);
        }

        public static LmuWeekendSetupReport OkReport() => new(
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
        public string? AutomationBlockReason { get; set; }
        public string SteamLaunchUri => "steam://rungameid/2399420";
        public List<string> LaunchCalls { get; } = new();
        public string? ResolveExecutablePath(string d)
        {
            if (string.IsNullOrWhiteSpace(d)) return null;
            var exe = Path.Combine(d, "LeMansUltimate.exe");
            return File.Exists(exe) ? exe : null;
        }

        public Task LaunchAsync(string installDirectory, CancellationToken ct)
        {
            LaunchCalls.Add(installDirectory);
            return Task.CompletedTask;
        }
    }

    private static LmuWeekendSetupRequest Request() => new(
        "wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95,
        [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))]);

    private string WriteEvidenceFile()
    {
        var path = Path.Combine(_dir, "race-result.xml");
        File.WriteAllText(path, ValidXml, Encoding.UTF8);
        return path;
    }

    private LmuCollectedSession Collected(string sourcePath, bool dnf = false)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        var evidence = new LmuEvidenceFile(
            sourcePath, bytes.LongLength, File.GetLastWriteTimeUtc(sourcePath),
            Convert.ToHexString(SHA256.HashData(bytes)), "1.4000", "Race",
            new DateTime(2026, 1, 1, 12, 0, 0));
        var result = new LmuSessionResult(1, dnf, 0, []);
        var checks = new List<LmuSettingCheck>
        {
            new("Track", "8 Hours of Bahrain", "8 Hours of Bahrain", LmuCheckStatus.Verified),
            new("Car", "car-1", "car-1", LmuCheckStatus.Verified),
            new("Session", "Race", "Race", LmuCheckStatus.Verified),
            new("Length", "10 min", "10 min", LmuCheckStatus.Verified),
        };
        return new LmuCollectedSession(result, checks, evidence);
    }

    private async Task<(LmuAutomationCoordinator Coordinator, FakeBridge Bridge, FakeLauncher Launcher, LmuRunStore RunStore, LmuEvidenceStore EvidenceStore)> HarnessAsync(bool createExecutable = true, bool manualResultChecks = false)
    {
        var bridge = new FakeBridge();
        var launcher = new FakeLauncher();
        var runStore = new LmuRunStore(_dir);
        var evidenceStore = new LmuEvidenceStore(_dir);
        var settingsStore = new LmuSettingsStore(_dir);

        var installDir = Path.Combine(_dir, "install");
        Directory.CreateDirectory(installDir);
        if (createExecutable)
            File.WriteAllText(Path.Combine(installDir, "LeMansUltimate.exe"), "fake");
        await settingsStore.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = installDir });

        var coordinator = new LmuAutomationCoordinator(
            bridge, launcher, settingsStore, runStore, evidenceStore, TimeSpan.FromSeconds(1),
            operationLockPath: null, operationGuard: null, operationLeaseTimeout: null,
            manualResultChecks: manualResultChecks);
        return (coordinator, bridge, launcher, runStore, evidenceStore);
    }

    [Fact]
    public async Task Protected_game_is_rejected_before_setup_or_run_persistence()
    {
        var (coordinator, bridge, launcher, runStore, _) = await HarnessAsync(manualResultChecks: true);
        launcher.AutomationBlockReason = LmuProcessProtection.ProtectedMessage;

        var error = await Assert.ThrowsAsync<LmuAutomationPreAdmissionException>(() => coordinator.StartAsync(Request(), false));

        Assert.Equal(LmuProcessProtection.ProtectedMessage, error.Message);
        Assert.Equal(0, bridge.SetupCalls);
        Assert.Null(await runStore.LoadAsync());
    }

    [Fact]
    public async Task Manual_results_wait_after_loading_and_retain_qualifying_until_race_is_available()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync(manualResultChecks: true);
        var request = Request() with { Sessions = [
            LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(10)),
            LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))] };
        var loaded = await coordinator.StartAsync(request, false);
        Assert.Equal(LmuRunStatus.AwaitingResult, loaded.Status);
        Assert.Equal(0, bridge.AwaitCalls);

        // Leaving after qualifying is a valid saved weekend, never a failed race start.
        var qPath = Path.Combine(_dir, "qualifying.xml");
        File.WriteAllText(qPath, ValidXml.Replace("<Race>", "<Qualify>").Replace("</Race>", "</Qualify>"));
        bridge.Await = (expected, _) => expected.Kind == SessionKind.Qualifying
            ? Task.FromResult(Collected(qPath)) : throw new LmuResultNotReadyException();
        var partial = await coordinator.ResumeMonitoringAsync();
        Assert.Equal(LmuRunStatus.AwaitingResult, partial.Status);
        Assert.Single(partial.Sessions);
        Assert.Equal(SessionKind.Qualifying, partial.Sessions[0].Kind);
        Assert.True(bridge.LastExpectation!.CheckOnce);
        Assert.True((await runStore.LoadAsync())!.IsUnresolved);

        var racePath = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(racePath));
        var reloadStart = DateTime.UtcNow;
        var resumed = new LmuNativeLoadWindow(reloadStart, reloadStart.AddSeconds(1));
        var complete = await coordinator.ResumeBoundMonitoringAsync(loaded.RunId, (_, _) => Task.CompletedTask,
            default, raceAfterResumedQualifying: resumed);
        Assert.Equal(LmuRunStatus.EvidenceCaptured, complete.Status);
        Assert.Equal(2, complete.Sessions.Count);
        Assert.Equal(resumed, bridge.LastExpectation!.NativeLoadWindow);
        Assert.Equal(loaded.NativeLoadWindow, (await runStore.LoadAsync())!.NativeLoadWindow);
        Assert.Equal(1, bridge.SetupCalls);
    }

    [Fact]
    public async Task Manual_result_check_connection_failure_keeps_the_weekend_retryable()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync(manualResultChecks: true);
        await coordinator.StartAsync(Request(), false);
        bridge.Await = (_, _) => throw new HttpRequestException("Temporarily unavailable");
        var interrupted = await coordinator.ResumeMonitoringAsync();
        Assert.Equal(LmuRunStatus.Interrupted, interrupted.Status);
        Assert.True(interrupted.IsUnresolved);
        bridge.Await = (_, _) => Task.FromResult(Collected(WriteEvidenceFile()));
        Assert.Equal(LmuRunStatus.EvidenceCaptured, (await coordinator.ResumeMonitoringAsync()).Status);
    }

    [Fact]
    public async Task Manual_standalone_waits_for_check_and_keeps_all_state_in_memory()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync(manualResultChecks: true);
        var request = Request() with { Sessions = [LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(15))] };
        var loaded = await coordinator.StartStandaloneAsync(request, SessionKind.Qualifying,
            _ => Task.FromResult<string?>(null), default);
        Assert.Equal(LmuRunStatus.AwaitingResult, loaded.Status);
        Assert.Equal(0, bridge.AwaitCalls);
        bridge.Await = (_, _) => throw new LmuResultNotReadyException();
        Assert.Equal(LmuRunStatus.AwaitingResult, (await coordinator.CheckStandaloneResultAsync(default)).Status);
        var path = Path.Combine(_dir, "placement.xml");
        File.WriteAllText(path, ValidXml.Replace("<Race>", "<Qualify>").Replace("</Race>", "</Qualify>"));
        bridge.Await = (_, _) => Task.FromResult(Collected(path));
        Assert.Equal(LmuRunStatus.EvidenceCaptured, (await coordinator.CheckStandaloneResultAsync(default)).Status);
        Assert.Null(await runStore.LoadAsync());
        Assert.Single(coordinator.Current!.Sessions);
        Assert.NotNull(coordinator.Current.Sessions[0].StandaloneEvidence);
    }

    private LmuRun ResumeRun(string runId, string? installDirectory = null, string? resultsRoot = null)
    {
        var install = installDirectory ?? Path.Combine(_dir, "install");
        var root = resultsRoot ?? Path.Combine(install, "UserData", "Log", "Results");
        return new LmuRun
        {
            RunId = runId,
            Status = LmuRunStatus.Interrupted,
            CreatedAtUtc = DateTime.UtcNow,
            NotBeforeUtc = DateTime.UtcNow,
            Request = new LmuRunRequestSnapshot("wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95, 1,
                [new LmuRunSessionRequest(SessionKind.Race, TimeSpan.FromMinutes(10))]),
            ExpectedTrackNames = ["8 Hours of Bahrain"],
            InstallDirectory = install,
            ResultsRoot = root,
        };
    }

    [Fact]
    public async Task HappyPathEndsEvidenceCapturedAndArchivesEvidence()
    {
        var (coordinator, bridge, _, runStore, evidenceStore) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source));
        var events = new List<LmuRun>();
        coordinator.Changed += (_, _) => throw new InvalidOperationException("Detached view.");
        coordinator.Changed += (_, run) => events.Add(run);

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.Single(run.Sessions);
        Assert.Equal(LmuRunSessionStatus.Collected, run.Sessions[0].Status);
        Assert.NotNull(run.Sessions[0].Evidence);
        Assert.True(File.Exists(run.Sessions[0].Evidence!.ArchivedPath));
        Assert.Equal(["8 Hours of Bahrain"], run.ExpectedTrackNames);
        Assert.NotEmpty(events);

        // Provenance separation: the run lives in lmu-run.json, never the draft career file.
        Assert.True(File.Exists(Path.Combine(_dir, LmuRunStore.DefaultFileName)));
        Assert.False(File.Exists(Path.Combine(_dir, "careers.draft.json")));
    }

    [Fact]
    public async Task RejectsADuplicateActiveRun()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Await = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        };

        var first = coordinator.StartAsync(Request(), launchIfNotRunning: false, CancellationToken.None);
        await Task.Delay(150); // let it reach AwaitingResult

        var ex = await Assert.ThrowsAnyAsync<LmuAutomationException>(() =>
            coordinator.StartAsync(Request(), launchIfNotRunning: false, CancellationToken.None));
        Assert.Contains("already exists", ex.Message);

        await coordinator.CancelAsync();
        await first;
    }

    [Fact]
    public async Task InitializeMarksAnActiveRunInterrupted()
    {
        var (coordinator, _, _, runStore, _) = await HarnessAsync();
        await runStore.SaveAsync(ResumeRun("stale-run") with { Status = LmuRunStatus.AwaitingResult });

        await coordinator.InitializeAsync();

        Assert.Equal(LmuRunStatus.Interrupted, coordinator.Current!.Status);
        Assert.Equal(LmuRunStatus.Interrupted, (await runStore.LoadAsync())!.Status);
    }

    [Fact]
    public async Task ResumeMonitoringNeverCallsSetup()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source));

        await runStore.SaveAsync(ResumeRun("resume-run"));

        var run = await coordinator.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.Equal(0, bridge.SetupCalls); // never setup/loadGame on resume
        Assert.Equal(1, bridge.AwaitCalls);
    }

    [Fact]
    public async Task ResumePassesTheFrozenResultsRootToTheBridge()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source));

        // A frozen install different from the one in settings: resume must use the run's frozen
        // root, never the mutable settings-derived directory.
        var frozenInstall = Path.Combine(_dir, "frozen-install");
        var frozenRoot = Path.Combine(frozenInstall, "UserData", "Log", "Results");
        await runStore.SaveAsync(ResumeRun("resume-run", frozenInstall));

        var run = await coordinator.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.Equal(frozenRoot, bridge.LastExpectation!.ResultsRoot);
    }

    [Fact]
    public async Task FailsClosedOnNotOk()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Setup = (_, _) => Task.FromResult(new LmuWeekendSetupReport(
            Ok: false,
            Steps: [new LmuSetupStep("Select season", false, "Season mismatch")],
            Checks: [],
            ResolvedTrackNames: null));

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("Season mismatch", run.Detail);
    }

    [Fact]
    public async Task FailsClosedOnKeyUnverifiedReadBack()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        var report = FakeBridge.OkReport() with
        {
            Checks = FakeBridge.OkReport().Checks
                .Where(c => c.Name != "Car")
                .Append(new LmuSettingCheck("Car", "car-1", "", LmuCheckStatus.Unverified))
                .ToList(),
        };
        bridge.Setup = (_, _) => Task.FromResult(report);

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("Car", run.Detail);
    }

    [Fact]
    public async Task FailsClosedWhenAKeyReadBackIsMissing()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        var report = FakeBridge.OkReport() with
        {
            Checks = FakeBridge.OkReport().Checks
                .Where(c => c.Name != "Sessions")
                .ToList(),
        };
        bridge.Setup = (_, _) => Task.FromResult(report);

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("Sessions", run.Detail);
    }

    [Fact]
    public async Task FailsClosedOnEmptyResolvedTrackNames()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Setup = (_, _) => Task.FromResult(FakeBridge.OkReport() with { ResolvedTrackNames = [] });

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("wildcard", run.Detail);
    }

    [Fact]
    public async Task FailsClosedWhenEvidenceHashMismatches()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        var collected = Collected(source) with
        {
            Evidence = Collected(source).Evidence with { Sha256 = "DEADBEEF" },
        };
        bridge.Await = (_, _) => Task.FromResult(collected);

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("changed", run.Detail);
    }

    [Fact]
    public async Task EndsPendingReviewWhenADnfIsObserved()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source, dnf: true));

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        // DNF is never settled: evidence is captured but the run stays a candidate for review.
        Assert.Equal(LmuRunStatus.PendingReview, run.Status);
        Assert.Single(run.Sessions);
        Assert.Equal(LmuRunSessionStatus.Collected, run.Sessions[0].Status);
        Assert.True(run.Sessions[0].Result!.DidNotFinish);
    }

    [Fact]
    public async Task CancelMarksTheRunInterrupted()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Await = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        };

        var task = coordinator.StartAsync(Request(), launchIfNotRunning: false, CancellationToken.None);
        await Task.Delay(150);
        await coordinator.CancelAsync();

        var run = await task;
        Assert.Equal(LmuRunStatus.Interrupted, run.Status);
    }

    [Fact]
    public async Task ExternalCancellationMarksTheRunInterrupted()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Await = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        };

        using var external = new CancellationTokenSource();
        var task = coordinator.StartAsync(Request(), launchIfNotRunning: false, external.Token);
        await Task.Delay(150);
        external.Cancel();

        var run = await task;
        Assert.Equal(LmuRunStatus.Interrupted, run.Status);
    }

    [Fact]
    public async Task GenericErrorFinalizesTheRunFailed()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync();
        bridge.Await = (_, _) => throw new InvalidOperationException("boom");

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.Failed, run.Status);
        Assert.Contains("boom", run.Detail);
        Assert.Equal(LmuRunStatus.Failed, (await runStore.LoadAsync())!.Status); // durable, not left active
    }

    [Fact]
    public async Task AbandonMarksTheRunAbandoned()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        bridge.Await = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        };

        var task = coordinator.StartAsync(Request(), launchIfNotRunning: false, CancellationToken.None);
        await Task.Delay(150);
        await coordinator.AbandonAsync("User gave up");

        var run = await task;
        Assert.Equal(LmuRunStatus.Abandoned, run.Status);
        Assert.Contains("User gave up", run.Detail);
    }

    [Fact]
    public async Task RejectsStartWhileAnInterruptedRunReservesTheSlot()
    {
        var (coordinator, _, _, runStore, _) = await HarnessAsync();
        await runStore.SaveAsync(ResumeRun("interrupted-run"));

        var ex = await Assert.ThrowsAnyAsync<LmuAutomationException>(() =>
            coordinator.StartAsync(Request(), launchIfNotRunning: false));

        Assert.Contains("already exists", ex.Message);
        Assert.Equal(LmuRunStatus.Interrupted, (await runStore.LoadAsync())!.Status); // untouched, not overwritten
    }

    [Fact]
    public async Task IdleAbandonMarksAnInterruptedRunAbandoned()
    {
        var (coordinator, _, _, runStore, _) = await HarnessAsync();
        await runStore.SaveAsync(ResumeRun("interrupted-run"));

        await coordinator.AbandonAsync("User gave up");

        var run = await runStore.LoadAsync();
        Assert.Equal(LmuRunStatus.Abandoned, run!.Status);
        Assert.Contains("User gave up", run.Detail);
    }

    [Fact]
    public async Task RejectsInstallWithoutARecognizedExecutable()
    {
        var (coordinator, _, _, runStore, _) = await HarnessAsync(createExecutable: false);

        var ex = await Assert.ThrowsAsync<LmuAutomationException>(() =>
            coordinator.StartAsync(Request(), launchIfNotRunning: false));

        Assert.Contains("executable", ex.Message);
        Assert.Null(await runStore.LoadAsync()); // nothing persisted
    }

    [Fact]
    public async Task LaunchesWhenRequestedAndNotRunning()
    {
        var (coordinator, bridge, launcher, _, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source));

        var probes = 0;
        bridge.Probe = _ =>
        {
            probes++;
            // Not running before launch, running after.
            return Task.FromResult(new LmuSimulatorStatus(probes > 1, "ok"));
        };

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: true);

        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.Single(launcher.LaunchCalls);
    }

    [Fact]
    public async Task RejectsAnInvalidRequestWithoutPersistingOrCallingSetup()
    {
        var (coordinator, bridge, _, runStore, _) = await HarnessAsync();

        await Assert.ThrowsAnyAsync<LmuAutomationException>(() =>
            coordinator.StartAsync(Request() with { Season = null }, launchIfNotRunning: false));

        Assert.Equal(0, bridge.SetupCalls);
        Assert.Null(await runStore.LoadAsync());
    }

    private async Task<LmuRun> CollectedRunAsync(LmuRunStore runStore, LmuEvidenceStore evidenceStore, string runId)
    {
        var source = WriteEvidenceFile();
        var bytes = File.ReadAllBytes(source);
        var evidence = new LmuEvidenceFile(
            source, bytes.LongLength, File.GetLastWriteTimeUtc(source),
            Convert.ToHexString(SHA256.HashData(bytes)), "1.4000", "Race",
            new DateTime(2026, 1, 1, 12, 0, 0));
        var archived = await evidenceStore.ArchiveAsync(runId, evidence);

        var run = ResumeRun(runId) with
        {
            Sessions =
            [
                new LmuRunSession
                {
                    Kind = SessionKind.Race,
                    Status = LmuRunSessionStatus.Collected,
                    Evidence = archived,
                    Result = new LmuSessionResult(1, false, 0, []),
                    PostChecks =
                    [
                        new LmuSettingCheck("Track", "8 Hours of Bahrain", "8 Hours of Bahrain", LmuCheckStatus.Verified),
                        new LmuSettingCheck("Car", "car-1", "car-1", LmuCheckStatus.Verified),
                        new LmuSettingCheck("Session", "Race", "Race", LmuCheckStatus.Verified),
                        new LmuSettingCheck("Length", "10 min", "10 min", LmuCheckStatus.Verified),
                    ],
                },
            ],
        };
        await runStore.SaveAsync(run);
        return run;
    }

    [Fact]
    public async Task ResumeSkipsAnAlreadyCollectedSessionAfterVerifyingItsArchive()
    {
        var (coordinator, bridge, _, runStore, evidenceStore) = await HarnessAsync();
        await CollectedRunAsync(runStore, evidenceStore, "resume-run");

        // The already-collected session must be skipped WITHOUT re-awaiting, after its archived
        // evidence is verified.
        bridge.Await = (_, _) => throw new InvalidOperationException("Await should not be called");

        var resumed = await coordinator.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.EvidenceCaptured, resumed.Status);
        Assert.Equal(0, bridge.AwaitCalls);
    }

    [Fact]
    public async Task ResumeFailsWhenASkippedArchiveIsTampered()
    {
        var (coordinator, _, _, runStore, evidenceStore) = await HarnessAsync();
        var run = await CollectedRunAsync(runStore, evidenceStore, "resume-run");

        File.WriteAllBytes(run.Sessions[0].Evidence!.ArchivedPath, Encoding.UTF8.GetBytes("<tampered/>"));

        var resumed = await coordinator.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.Failed, resumed.Status);
        Assert.Contains("verification failed", resumed.Detail);
    }

    [Fact]
    public async Task ResumeFailsWhenASkippedArchiveIsDeleted()
    {
        var (coordinator, _, _, runStore, evidenceStore) = await HarnessAsync();
        var run = await CollectedRunAsync(runStore, evidenceStore, "resume-run");

        File.Delete(run.Sessions[0].Evidence!.ArchivedPath);

        var resumed = await coordinator.ResumeMonitoringAsync();

        Assert.Equal(LmuRunStatus.Failed, resumed.Status);
        Assert.Contains("verification failed", resumed.Detail);
    }

    [Fact]
    public async Task StartNormalizesARelativeInstallDirectoryToAbsolute()
    {
        var (coordinator, bridge, _, _, _) = await HarnessAsync();
        var source = WriteEvidenceFile();
        bridge.Await = (_, _) => Task.FromResult(Collected(source));

        var installDir = Path.Combine(_dir, "install"); // created by HarnessAsync
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, installDir);
        Assert.False(Path.IsPathRooted(relative)); // ensure we actually exercise normalization
        await new LmuSettingsStore(_dir).SaveAsync(LmuSettings.Default(1) with { InstallDirectory = relative });

        var run = await coordinator.StartAsync(Request(), launchIfNotRunning: false);

        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.True(Path.IsPathRooted(run.InstallDirectory));
        Assert.Equal(Path.GetFullPath(installDir), run.InstallDirectory);
    }

    [Fact]
    public async Task UnderLeaseRecheckRejectionDoesNotFinalizeAnotherRun()
    {
        var bridge = new FakeBridge();
        var launcher = new FakeLauncher();
        var settingsStore = new LmuSettingsStore(_dir);
        var evidenceStore = new LmuEvidenceStore(_dir);

        var installDir = Path.Combine(_dir, "install");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "LeMansUltimate.exe"), "fake");
        await settingsStore.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = installDir });

        // A run from "another process" appears between the pre-check and the under-lease re-check.
        var other = ResumeRun("other-run");
        var runStore = new InjectingRunStore(_dir, other);
        var coordinator = new LmuAutomationCoordinator(
            bridge, launcher, settingsStore, runStore, evidenceStore, TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAnyAsync<LmuAutomationException>(() =>
            coordinator.StartAsync(Request(), launchIfNotRunning: false));
        Assert.Contains("already exists", ex.Message);

        // The OTHER unresolved run must NOT have been finalized to Failed by the failure cleanup.
        var onDisk = await new LmuRunStore(_dir).LoadAsync();
        Assert.NotNull(onDisk);
        Assert.Equal(LmuRunStatus.Interrupted, onDisk!.Status);
    }

    [Fact]
    public async Task CancelAfterLeaseAcquisitionFailureDoesNotThrow()
    {
        var (coordinator, _, _, _, _) = await HarnessAsync();

        // Hold the operation lease so Start's lease acquisition blocks, then cancel it.
        var lockPath = Path.Combine(_dir, "lmu-operation.lock");
        using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        using var cts = new CancellationTokenSource();
        var task = coordinator.StartAsync(Request(), launchIfNotRunning: false, cts.Token);
        await Task.Delay(150);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        // After the failed operation, Cancel/Abandon must not throw ObjectDisposedException
        // (the in-progress token source must have been unpublished before disposal).
        await coordinator.CancelAsync();
        await coordinator.AbandonAsync("cleanup");
    }

    private sealed class InjectingRunStore : LmuRunStore
    {
        private readonly LmuRun _injected;
        private int _loadCalls;

        public InjectingRunStore(string directory, LmuRun injected) : base(directory) => _injected = injected;

        public override async Task<LmuRun?> LoadAsync(CancellationToken ct = default)
        {
            // Simulate another process persisting an unresolved run after this process's pre-check
            // but before its under-lease re-check.
            if (Interlocked.Increment(ref _loadCalls) == 2)
            {
                await base.SaveAsync(_injected, ct);
                return _injected;
            }
            return await base.LoadAsync(ct);
        }
    }
}
