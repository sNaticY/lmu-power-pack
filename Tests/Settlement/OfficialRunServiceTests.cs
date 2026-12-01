using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Tests.Lmu.Availability;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialRunServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Temp", "opencode", "official-run-tests", Guid.NewGuid().ToString("N"));
    private static readonly CareerId Career = new("official");
    private static readonly EventId Event = new("single");
    private const string Xml = """
        <rFactorXML version="1.0"><RaceResults>
        <TimeString>2026/01/01 12:00:00</TimeString><TrackVenue>Venue</TrackVenue>
        <TrackEvent>8 Hours of Bahrain</TrackEvent><GameVersion>1.4000</GameVersion>
        <Race><Minutes>10</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
        <VehFile>car.VEH</VehFile><VehName>Car</VehName><CarClass>GT3</CarClass><CarType>GT3</CarType>
        <Position>1</Position><ClassPosition>1</ClassPosition><FinishStatus>Finished Normally</FinishStatus>
        <Laps>1</Laps><Pitstops>0</Pitstops></Driver></Race></RaceResults></rFactorXML>
        """;

    private static LmuWeekendSetupRequest Request() => new("wec2025", "track-1", "car-1", "LMGT3",
        ["GT3"], 20, 95, [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))]);

    private sealed class FakeBridge : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public int SetupCalls { get; private set; }
        public int AwaitCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public Func<CancellationToken, Task<LmuSimulatorStatus>> Probe { get; set; } = _ => Task.FromResult(new LmuSimulatorStatus(true, "ready"));
        public Func<LmuWeekendSetupRequest, CancellationToken, Task<LmuWeekendSetupReport>> Setup { get; set; } = (_, _) => Task.FromResult(Ok());
        public Func<LmuSessionExpectation, CancellationToken, Task<LmuCollectedSession>> Await { get; set; } = (_, _) => throw new InvalidOperationException("No fixture");
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) { ProbeCalls++; return Probe(ct); }
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) { SetupCalls++; return Setup(request, ct); }
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct) { AwaitCalls++; return Await(expectation, ct); }
        private static LmuWeekendSetupReport Ok() => new(true, [],
            new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(), ["8 Hours of Bahrain"]);
    }

    private sealed class FakeLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public int Calls { get; private set; }
        public Func<Task>? OnLaunch { get; set; }
        public string? ResolveExecutablePath(string installDirectory) => Path.Combine(installDirectory, "LeMansUltimate.exe");
        public async Task LaunchAsync(string installDirectory, CancellationToken ct) { Calls++; if (OnLaunch is not null) await OnLaunch(); }
    }

    private sealed record Harness(OfficialCareerStore Careers, LmuRunStore Runs, LmuAutomationCoordinator Coordinator,
        OfficialRunService Service, OfficialAttemptBinding Binding, FakeBridge Bridge, FakeLauncher Launcher);

    private async Task<Harness> CreateAsync(OfficialCareerStore? careers = null, LmuRunStore? runs = null, bool bind = true)
    {
        Directory.CreateDirectory(_dir);
        careers ??= new OfficialCareerStore(_dir);
        runs ??= new LmuRunStore(_dir);
        var settings = new LmuSettingsStore(_dir);
        var install = Path.Combine(_dir, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        await careers.CreateAsync(Career, Ownership.Empty);
        var definition = new EventDefinition(Event, "Race", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
            [new StageDefinition(new StageId("stage"), "Stage", []) { RaceInfo = new("Display venue, NOT an asset id", "Race", 10) }], []);
        OfficialAttemptBinding binding;
        if (bind)
        {
            var result = await new OfficialEntryService(careers, new ContentCatalog([definition])).BeginAsync(
                Career, Event, [SessionKind.Race], "rules-v0.5", 0);
            binding = Assert.IsType<OfficialEntryResult.Bound>(result).Binding;
        }
        else binding = null!;
        var bridge = new FakeBridge();
        var launcher = new FakeLauncher();
        var coordinator = new LmuAutomationCoordinator(bridge, launcher, settings, runs, new LmuEvidenceStore(_dir), TimeSpan.FromSeconds(1));
        bridge.Await = async (expectation, _) =>
        {
            var path = Path.Combine(_dir, "fixture.xml");
            await File.WriteAllTextAsync(path, Xml);
            var bytes = await File.ReadAllBytesAsync(path);
            return new LmuCollectedSession(new LmuSessionResult(1, false, 0, []), [],
                new LmuEvidenceFile(path, bytes.Length, File.GetLastWriteTimeUtc(path), Convert.ToHexString(SHA256.HashData(bytes)),
                     "1.4000", "Race", new DateTime(2026, 1, 1, 12, 0, 0), expectation.NativeSessionId));
        };
        return new(careers, runs, coordinator, new OfficialRunService(careers, coordinator, runs), binding, bridge, launcher);
    }

    private static Task<LmuRun> Start(Harness h, bool launch = false, long revision = 1) =>
        h.Service.StartAsync(Career, h.Binding.AttemptId, Request(), launch, revision);

    private static async Task<LmuRun> StartNative(Harness h)
    {
        h.Bridge.Setup = (_, _) => Task.FromResult(new LmuWeekendSetupReport(true, [],
            new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(),
            ["8 Hours of Bahrain"], NativeSessionId: 987654321));
        return await Start(h);
    }

    [Fact]
    public async Task IdleCloseStopsAStuckObserverButNeverStopsAnActivelyDrivenAttempt()
    {
        var h = await CreateAsync();
        var watching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Bridge.Await = async (_, ct) =>
        {
            watching.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("The observer should be cancelled.");
        };
        var running = StartNative(h);
        await watching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var activity = new CloseActivity();
        var coordinator = new OfficialCareerCoordinator(h.Careers, TestContentSource.Instance,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses())),
            h.Service,
            new OfficialQualifyingEndService(h.Careers, new LmuEvidenceStore(_dir)),
            CareerCapabilities.IsolatedTest, activity: activity);
        var preview = await coordinator.PreviewCloseAttemptAsync(Career, h.Binding.AttemptId);
        Assert.NotNull(preview.Intent);
        activity.Active = true;
        Assert.False((await coordinator.CloseAttemptAsync(Guid.NewGuid(), preview.Intent!)).IsSuccess);
        Assert.False(running.IsCompleted);
        activity.Active = false;
        var closed = await coordinator.CloseAttemptAsync(Guid.NewGuid(), preview.Intent!).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(closed.IsSuccess, closed.Reason);
        Assert.Equal(LmuRunStatus.Interrupted, (await running).Status);
        Assert.False((await h.Runs.LoadAsync())!.IsUnresolved);
        Assert.Null((await h.Careers.LoadAsync(Career))!.ActiveBinding);
        Assert.Equal(1, h.Bridge.SetupCalls);
        Assert.Equal(0, h.Launcher.Calls);
    }

    private sealed class CloseActivity : ILmuAttemptActivity
    {
        internal bool Active;
        public Task<LmuAttemptActivity> ObserveAsync(long? id, CancellationToken ct) =>
            Task.FromResult(new LmuAttemptActivity(Active, false, Active ? "Still driving this attempt." : "Idle."));
    }

    [Fact]
    public async Task NativeRecoveryRepairsLatestFromCareerAndReplaysAfterRestartWithoutAwards()
    {
        var h = await CreateAsync();
        var run = await StartNative(h);
        await h.Runs.SaveAsync(run with { NativeSessionId = null });
        var before = (await h.Careers.LoadAsync(Career))!;
        var preview = await h.Service.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId);
        Assert.NotNull(preview.Intent);
        Assert.Equal("career checkpoint", preview.Source);
        Assert.Null((await h.Runs.LoadAsync())!.NativeSessionId); // preview is read-only
        var request = Guid.NewGuid();
        var applied = await h.Service.RecoverNativeBindingAsync(request, preview.Intent!);
        Assert.False(applied.Replayed);
        var after = (await h.Careers.LoadAsync(Career))!;
        Assert.Equal(987654321, (await h.Runs.LoadAsync())!.NativeSessionId);
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Single(after.ActiveExecution!.NativeBindingRecoveries!.Value);
        Assert.Equal(before.Career.Grade, after.Career.Grade);
        Assert.Equal(before.Career.Participation.OrderBy(e => e.Key.Value), after.Career.Participation.OrderBy(e => e.Key.Value));
        Assert.Equal(before.Career.ClaimedGoals.OrderBy(g => g.Value), after.Career.ClaimedGoals.OrderBy(g => g.Value));
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.Safety), OfficialCareerStore.PayloadFingerprint(after.Safety));
        Assert.Equal(OfficialReconciliationStatus.LinkedRunAvailable, (await h.Service.ReconcileAsync(Career)).Status);

        var restarted = new OfficialRunService(new OfficialCareerStore(_dir), h.Coordinator, new LmuRunStore(_dir));
        Assert.True((await restarted.RecoverNativeBindingAsync(request, preview.Intent!)).Replayed);
        Assert.Equal(after.Revision, (await h.Careers.LoadAsync(Career))!.Revision);
        Assert.Null((await restarted.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId)).Intent);
        Assert.Equal(1, h.Bridge.SetupCalls);
        Assert.Equal(1, h.Bridge.AwaitCalls);
        Assert.Equal(0, h.Launcher.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRecoveryRestoresCareerAndReviewAssociationOnlyFromTheExactBoundRun(bool fromBackup)
    {
        var h = await CreateAsync();
        var nativeRun = await StartNative(h);
        await h.Careers.MutateAsync(Career, null, (s, _) =>
        {
            var execution = s.ActiveExecution!;
            static LmuArchivedEvidence Strip(LmuArchivedEvidence a) => a with { NativeSessionId = null, NativeLoadTimestamp = null };
            return (s with
            {
                ActiveExecution = execution with { NativeSessionId = null,
                    Checkpoint = execution.Checkpoint! with { NativeSessionId = null,
                        Sessions = execution.Checkpoint.Sessions.Select(c => c with { Evidence = Strip(c.Evidence!) }).ToImmutableArray() } },
                Reviews = s.Reviews.Select(r => r with { Evidence = r.Evidence with { Archive = Strip(r.Evidence.Archive) } }).ToImmutableArray(),
                Revision = s.Revision + 1
            }, true);
        }, CancellationToken.None);
        if (fromBackup) await h.Runs.SaveAsync(nativeRun with { NativeSessionId = null });
        var preview = await h.Service.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId);
        Assert.Equal(fromBackup ? "run backup" : "bound run record", preview.Source);
        Assert.NotNull(preview.Intent);
        await h.Service.RecoverNativeBindingAsync(Guid.NewGuid(), preview.Intent!);
        var restored = (await h.Careers.LoadAsync(Career))!;
        Assert.Equal(987654321, restored.ActiveExecution!.NativeSessionId);
        Assert.All(restored.Reviews, r => Assert.Equal(987654321, r.Evidence.Archive.NativeSessionId));
        Assert.Equal(OfficialReconciliationStatus.LinkedRunAvailable, (await h.Service.ReconcileAsync(Career)).Status);
    }

    [Fact]
    public async Task NativeRecoveryNeverInventsAnIdentityWhenAllOriginalCopiesLackIt()
    {
        var h = await CreateAsync();
        await Start(h);
        var bytes = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var preview = await h.Service.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId);
        Assert.Null(preview.Intent);
        Assert.Contains("No original uniqueSessionID", preview.Reason);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
        Assert.Equal(1, h.Bridge.SetupCalls);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("other-run")]
    [InlineData("conflicting-native")]
    public async Task NativeRecoveryRejectsStaleConfirmationOrAConflictingRunWithoutOverwriting(string change)
    {
        var h = await CreateAsync();
        var run = await StartNative(h);
        var missing = run with { NativeSessionId = null };
        await h.Runs.SaveAsync(missing);
        var preview = await h.Service.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId);
        Assert.NotNull(preview.Intent);
        if (change == "revision")
            await h.Careers.MutateAsync(Career, null, (s, _) => (s with { Revision = s.Revision + 1 }, true), CancellationToken.None);
        else if (change == "other-run")
            await h.Runs.SaveAsync(missing with { RunId = "another-dispatch" });
        else
            await h.Runs.SaveAsync(run with { NativeSessionId = 111,
                Sessions = run.Sessions.Select(s => s with { Evidence = s.Evidence! with { NativeSessionId = 111 } }).ToList() });
        var beforeCareer = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var beforeRun = await File.ReadAllBytesAsync(h.Runs.FilePath);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Service.RecoverNativeBindingAsync(Guid.NewGuid(), preview.Intent!));
        Assert.Equal(beforeCareer, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
        Assert.Equal(beforeRun, await File.ReadAllBytesAsync(h.Runs.FilePath));
    }

    [Fact]
    public async Task NativeRecoveryCanFinishAFailedLatestPromotionWithTheSameConfirmation()
    {
        var runs = new FaultingRuns(_dir);
        var h = await CreateAsync(runs: runs);
        var run = await StartNative(h);
        await runs.SaveAsync(run with { NativeSessionId = null });
        var preview = await h.Service.PreviewNativeBindingRecoveryAsync(Career, h.Binding.AttemptId);
        Assert.NotNull(preview.Intent);
        runs.FailStatusOnce = LmuRunStatus.EvidenceCaptured;
        var request = Guid.NewGuid();
        await Assert.ThrowsAsync<LmuPersistenceException>(() => h.Service.RecoverNativeBindingAsync(request, preview.Intent!));
        var committed = (await h.Careers.LoadAsync(Career))!;
        Assert.Single(committed.ActiveExecution!.NativeBindingRecoveries!.Value);
        Assert.Null((await runs.LoadAsync())!.NativeSessionId);
        Assert.True((await h.Service.RecoverNativeBindingAsync(request, preview.Intent!)).Replayed);
        Assert.Equal(committed.Revision, (await h.Careers.LoadAsync(Career))!.Revision);
        Assert.Equal(987654321, (await runs.LoadAsync())!.NativeSessionId);
    }

    [Fact]
    public async Task Intent_and_exact_full_setup_are_durable_before_probe_launch_or_setup()
    {
        var h = await CreateAsync();
        async Task AssertCheckpoint(LmuRunStatus status)
        {
            var snapshot = (await new OfficialCareerStore(_dir).LoadAsync(Career))!;
            var execution = snapshot.ActiveExecution!;
            Assert.Equal(h.Binding.AttemptId, execution.AttemptId);
            Assert.Equal(status, execution.Checkpoint!.Status);
            Assert.Equal(execution.RunId, (await h.Runs.LoadAsync())!.RunId);
            Assert.Equal("track-1", execution.Setup.TrackAssetId);
            Assert.Equal(Request().Sessions[0].Weather, execution.Setup.Sessions[0].Weather);
            Assert.Equal(Request().Sessions[0].Road, execution.Setup.Sessions[0].Road);
            Assert.Equal(Request().Sessions[0].StartTime, execution.Setup.Sessions[0].StartTime);
            Assert.Equal(h.Binding.Sessions[0].SessionId, snapshot.ActiveBinding!.Sessions[0].SessionId);
        }
        h.Bridge.Probe = async _ =>
        {
            if (h.Bridge.ProbeCalls == 1) { await AssertCheckpoint(LmuRunStatus.Created); return new(false, "not running"); }
            return new(true, "ready");
        };
        h.Launcher.OnLaunch = () => AssertCheckpoint(LmuRunStatus.Launching);
        h.Bridge.Setup = async (_, _) =>
        {
            await AssertCheckpoint(LmuRunStatus.SettingUp);
            return new(true, [], new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(), ["8 Hours of Bahrain"]);
        };
        var run = await Start(h, launch: true);
        Assert.Equal(LmuRunStatus.EvidenceCaptured, run.Status);
        Assert.Equal(1, h.Launcher.Calls);
        Assert.Equal(1, h.Bridge.SetupCalls);
        var final = (await h.Careers.LoadAsync(Career))!;
        var candidate = Assert.Single(final.ActiveExecution!.Checkpoint!.Sessions);
        Assert.Equal(h.Binding.Sessions[0].SessionId, candidate.SessionId);
        Assert.True(File.Exists(candidate.Evidence!.ArchivedPath));
        Assert.Empty(final.Career.ClaimedGoals);
        Assert.Empty(final.SafetyLedger);
        Assert.Equal(2.5m, final.Safety.GradeScore);
    }

    [Fact]
    public async Task Full_setup_is_detached_from_mutable_caller_lists_before_waiting()
    {
        var h = await CreateAsync();
        var grid = new List<string> { "GT3" };
        var weather = new List<LmuWeatherNode> { new(LmuSkyCover.Clear, 0) };
        var sessions = new List<LmuWeekendSession> { Request().Sessions[0] with { Weather = weather } };
        var pending = h.Service.StartAsync(Career, h.Binding.AttemptId, Request() with { GridClasses = grid, Sessions = sessions }, false, 1);
        grid.Clear(); weather.Clear(); sessions.Clear();
        Assert.Equal(LmuRunStatus.EvidenceCaptured, (await pending).Status);
        var setup = (await h.Careers.LoadAsync(Career))!.ActiveExecution!.Setup;
        Assert.Equal("GT3", Assert.Single(setup.GridClasses));
        Assert.Single(Assert.Single(setup.Sessions).Weather);
    }

    [Fact]
    public async Task Retrying_start_never_reloads_and_reconciliation_is_read_only()
    {
        var h = await CreateAsync();
        var first = await Start(h);
        var before = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var revision = (await h.Careers.LoadAsync(Career))!.Revision;
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Start(h, revision: revision));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        var restarted = new OfficialRunService(new OfficialCareerStore(_dir), h.Coordinator, h.Runs);
        var state = await restarted.ReconcileAsync(Career);
        Assert.Equal(OfficialReconciliationStatus.LinkedRunAvailable, state.Status);
        Assert.Equal(first.RunId, state.Execution!.RunId);
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
        Assert.Equal(1, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task Competing_dispatches_cannot_both_execute()
    {
        var h = await CreateAsync();
        var other = new OfficialRunService(new OfficialCareerStore(_dir), h.Coordinator, h.Runs);
        async Task<object> Attempt(OfficialRunService service)
        {
            try { return await service.StartAsync(Career, h.Binding.AttemptId, Request(), false, 1); }
            catch (OfficialPersistenceException ex) { return ex; }
        }
        var results = await Task.WhenAll(Attempt(h.Service), Attempt(other));
        Assert.Single(results, r => r is LmuRun);
        Assert.Single(results, r => r is OfficialPersistenceException { Error: OfficialPersistenceError.Conflict });
        Assert.Equal(1, h.Bridge.SetupCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Intent_commit_failure_blocks_all_LMU_effects_even_if_promotion_succeeded(bool afterPromotion)
    {
        var careers = new FaultingCareers(_dir);
        var h = await CreateAsync(careers);
        careers.FailIntent = true;
        careers.AfterPromotion = afterPromotion;
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Start(h));
        Assert.Equal(OfficialPersistenceError.WriteFailed, error.Error);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.Equal(0, h.Bridge.ProbeCalls);
        Assert.Equal(0, h.Launcher.Calls);
        Assert.Null(await h.Runs.LoadAsync());
        var current = (await new OfficialCareerStore(_dir).LoadAsync(Career))!;
        Assert.Equal(afterPromotion, current.ActiveExecution is not null);
        if (afterPromotion)
        {
            Assert.Equal(OfficialReconciliationStatus.RunMissing, (await h.Service.ReconcileAsync(Career)).Status);
            Assert.Equal(OfficialPersistenceError.Conflict,
                (await Assert.ThrowsAsync<OfficialPersistenceException>(() => Start(h, revision: current.Revision))).Error);
        }
    }

    [Fact]
    public async Task Checkpoint_failure_before_created_run_cannot_launch_or_setup()
    {
        var careers = new FaultingCareers(_dir);
        var h = await CreateAsync(careers);
        careers.FailCreatedCheckpoint = true;
        await Assert.ThrowsAsync<LmuAutomationException>(() => Start(h, launch: true));
        Assert.NotNull((await h.Careers.LoadAsync(Career))!.ActiveExecution);
        Assert.Null((await h.Careers.LoadAsync(Career))!.ActiveExecution!.Checkpoint);
        Assert.Null(await h.Runs.LoadAsync());
        Assert.Equal(0, h.Bridge.ProbeCalls);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.Equal(0, h.Launcher.Calls);
    }

    [Fact]
    public async Task Failure_writing_collected_latest_does_not_erase_authoritative_candidate_during_cleanup()
    {
        var runs = new FaultingRuns(_dir) { FailCollected = true };
        var h = await CreateAsync(runs: runs);
        var final = await Start(h);
        Assert.Equal(LmuRunStatus.Failed, final.Status);
        var retained = Assert.Single((await h.Careers.LoadAsync(Career))!.ActiveExecution!.Checkpoint!.Sessions);
        Assert.NotNull(retained.Evidence);
        Assert.True(File.Exists(retained.Evidence!.ArchivedPath));
        Assert.Empty((await runs.LoadAsync())!.Sessions);
        Assert.Equal(OfficialReconciliationStatus.IdentityConflict, (await h.Service.ReconcileAsync(Career)).Status);
        Assert.Equal(h.Binding.Sessions[0].SessionId, retained.SessionId);
    }

    [Fact]
    public async Task Interruption_and_restart_resume_monitoring_only_with_original_session_and_run()
    {
        var h = await CreateAsync();
        var fixture = h.Bridge.Await;
        h.Bridge.Await = (_, _) => throw new OperationCanceledException("fixture interruption");
        var interrupted = await Start(h);
        Assert.Equal(LmuRunStatus.Interrupted, interrupted.Status);
        h.Bridge.Await = fixture;
        await h.Coordinator.InitializeAsync();
        var resumed = await new OfficialRunService(new OfficialCareerStore(_dir), h.Coordinator, h.Runs)
            .ResumeMonitoringAsync(Career, h.Binding.AttemptId);
        Assert.Equal(interrupted.RunId, resumed.RunId);
        Assert.Equal(LmuRunStatus.EvidenceCaptured, resumed.Status);
        Assert.Equal(1, h.Bridge.SetupCalls);
        Assert.Equal(0, h.Launcher.Calls);
        Assert.Equal(h.Binding.Sessions[0].SessionId,
            Assert.Single((await h.Careers.LoadAsync(Career))!.ActiveExecution!.Checkpoint!.Sessions).SessionId);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("request")]
    [InlineData("timestamp")]
    [InlineData("trackNames")]
    public async Task Resume_rechecks_identity_under_operation_lease_and_does_not_finalize_unrelated_latest(string change)
    {
        var h = await CreateAsync();
        h.Bridge.Await = (_, _) => throw new OperationCanceledException();
        var interrupted = await Start(h);
        var replacement = change switch
        {
            "run" => interrupted with { RunId = Guid.NewGuid().ToString("N") },
            "request" => interrupted with { Request = interrupted.Request with { TrackAssetId = "different-track" } },
            "trackNames" => interrupted with { ExpectedTrackNames = ["different venue"] },
            _ => interrupted with { NotBeforeUtc = interrupted.NotBeforeUtc.AddSeconds(1) }
        };
        await h.Runs.SaveAsync(replacement);
        var before = await File.ReadAllBytesAsync(h.Runs.FilePath);
        await Assert.ThrowsAsync<LmuAutomationException>(() => h.Service.ResumeMonitoringAsync(Career, h.Binding.AttemptId));
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Runs.FilePath));
        Assert.Equal(1, h.Bridge.AwaitCalls);
        Assert.Equal(1, h.Bridge.SetupCalls);
        Assert.Equal(change == "run" ? OfficialReconciliationStatus.LatestRunReplaced : OfficialReconciliationStatus.IdentityConflict,
            (await h.Service.ReconcileAsync(Career)).Status);
    }

    [Fact]
    public async Task Later_independent_run_can_replace_latest_without_losing_formal_candidate()
    {
        var h = await CreateAsync();
        var formal = await Start(h);
        var bytes = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var independent = await h.Coordinator.StartAsync(Request(), false);
        Assert.NotEqual(formal.RunId, independent.RunId);
        var state = await h.Service.ReconcileAsync(Career);
        Assert.Equal(OfficialReconciliationStatus.CandidateRetained, state.Status);
        Assert.Equal(formal.RunId, state.Execution!.RunId);
        Assert.Single(state.Execution.Checkpoint!.Sessions);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
    }

    [Theory]
    [InlineData("length")]
    [InlineData("kind")]
    [InlineData("invalid")]
    public async Task Invalid_or_unbound_setup_is_rejected_before_reserving_execution(string change)
    {
        var h = await CreateAsync();
        var request = change switch
        {
            "length" => Request() with { Sessions = [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(11))] },
            "kind" => Request() with { Sessions = [LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(10))] },
            _ => Request() with { AiDifficulty = double.NaN }
        };
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Service.StartAsync(Career, h.Binding.AttemptId, request, false, 1));
        Assert.Null((await h.Careers.LoadAsync(Career))!.ActiveExecution);
        Assert.Null(await h.Runs.LoadAsync());
        Assert.Equal(0, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task Run_without_pre_race_binding_cannot_enter_formal_path()
    {
        var h = await CreateAsync(bind: false);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Service.StartAsync(Career, AttemptId.New(), Request(), false, 0));
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.Null(await h.Runs.LoadAsync());
        Assert.Equal(OfficialReconciliationStatus.NoExecution, (await h.Service.ReconcileAsync(Career)).Status);
    }

    [Fact]
    public async Task Previous_formal_schema_without_optional_execution_field_is_read_without_rewrite()
    {
        var h = await CreateAsync();
        var node = JsonNode.Parse(await File.ReadAllTextAsync(h.Careers.SnapshotPath(Career)))!;
        node.AsObject().Remove("activeExecution");
        await File.WriteAllTextAsync(h.Careers.SnapshotPath(Career), node.ToJsonString());
        var bytes = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        Assert.Null((await new OfficialCareerStore(_dir).LoadAsync(Career))!.ActiveExecution);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
        Assert.Equal(LmuRunStatus.EvidenceCaptured, (await Start(h)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrupt_frozen_setup_or_candidate_binding_is_rejected_without_rewrite(bool candidate)
    {
        var h = await CreateAsync();
        await Start(h);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(h.Careers.SnapshotPath(Career)))!;
        if (candidate) node["activeExecution"]!["checkpoint"]!["sessions"]![0]!["sessionId"]!["value"] = "unbound";
        else node["activeExecution"]!["setup"]!["sessions"]![0]!["startTime"] = "Night";
        await File.WriteAllTextAsync(h.Careers.SnapshotPath(Career), node.ToJsonString());
        var bytes = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Service.ReconcileAsync(Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
    }

    [Fact]
    public async Task Losing_execution_header_does_not_allow_dispatching_same_bound_session_again()
    {
        var h = await CreateAsync();
        await Start(h);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(h.Careers.SnapshotPath(Career)))!;
        node["activeExecution"] = null;
        await File.WriteAllTextAsync(h.Careers.SnapshotPath(Career), node.ToJsonString());
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Start(h, revision: node["revision"]!.GetValue<long>()));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(1, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task Latest_created_write_failure_keeps_intent_without_any_LMU_effect_or_automatic_retry()
    {
        var runs = new FaultingRuns(_dir) { FailCreated = true };
        var h = await CreateAsync(runs: runs);
        await Assert.ThrowsAsync<LmuAutomationException>(() => Start(h, launch: true));
        var execution = (await h.Careers.LoadAsync(Career))!.ActiveExecution!;
        Assert.Equal(LmuRunStatus.Created, execution.Checkpoint!.Status);
        Assert.Null(await runs.LoadAsync());
        Assert.Equal(OfficialReconciliationStatus.RunMissing, (await h.Service.ReconcileAsync(Career)).Status);
        Assert.Equal(0, h.Bridge.ProbeCalls);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.Equal(0, h.Launcher.Calls);
    }

    [Theory]
    [InlineData(LmuRunStatus.Abandoned)]
    [InlineData(LmuRunStatus.Failed)]
    [InlineData(LmuRunStatus.EvidenceCaptured)]
    public async Task Terminal_checkpoint_ahead_of_latest_cannot_be_resurrected_by_resume(LmuRunStatus terminal)
    {
        var runs = new FaultingRuns(_dir) { FailStatusOnce = terminal };
        var h = await CreateAsync(runs: runs);
        if (terminal == LmuRunStatus.Abandoned)
            h.Bridge.Await = async (_, token) =>
            {
                await h.Coordinator.AbandonAsync("Explicit fixture abandon");
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Expected cancellation");
            };
        else if (terminal == LmuRunStatus.Failed)
            h.Bridge.Await = (_, _) => throw new IOException("Fixture failure after setup");
        await Assert.ThrowsAnyAsync<Exception>(() => Start(h));
        Assert.Equal(terminal, (await h.Careers.LoadAsync(Career))!.ActiveExecution!.Checkpoint!.Status);
        Assert.Equal(LmuRunStatus.AwaitingResult, (await runs.LoadAsync())!.Status);
        Assert.Equal(OfficialReconciliationStatus.IdentityConflict, (await h.Service.ReconcileAsync(Career)).Status);
        // Startup may interrupt the stale latest record, but cannot undo the formal decision.
        await h.Coordinator.InitializeAsync();
        Assert.Equal(LmuRunStatus.Interrupted, (await runs.LoadAsync())!.Status);
        var formalBytes = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career));
        var latestBytes = await File.ReadAllBytesAsync(runs.FilePath);
        await Assert.ThrowsAsync<LmuAutomationException>(() => h.Service.ResumeMonitoringAsync(Career, h.Binding.AttemptId));
        Assert.Equal(formalBytes, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(Career)));
        Assert.Equal(latestBytes, await File.ReadAllBytesAsync(runs.FilePath));
        Assert.Equal(1, h.Bridge.SetupCalls);
        Assert.Equal(1, h.Bridge.AwaitCalls);
        Assert.Equal(0, h.Launcher.Calls);
        Assert.Equal(OfficialReconciliationStatus.IdentityConflict, (await h.Service.ReconcileAsync(Career)).Status);
    }

    private sealed class FaultingCareers(string directory) : OfficialCareerStore(directory)
    {
        public bool FailIntent { get; set; }
        public bool FailCreatedCheckpoint { get; set; }
        public bool AfterPromotion { get; set; }
        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            var execution = JsonNode.Parse(File.ReadAllText(tempPath))!["activeExecution"];
            bool fail = (FailIntent && execution is not null) || (FailCreatedCheckpoint && execution?["checkpoint"]?["status"]?.GetValue<string>() == "Created");
            if (fail && !AfterPromotion) throw new IOException("Injected before formal promotion");
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (fail) throw new IOException("Injected after formal promotion");
        }
    }

    private sealed class FaultingRuns(string directory) : LmuRunStore(directory)
    {
        public bool FailCollected { get; set; }
        public bool FailCreated { get; set; }
        public LmuRunStatus? FailStatusOnce { get; set; }
        protected override void CommitSnapshot(string tempPath, bool targetExists)
        {
            if (FailStatusOnce is { } status && JsonNode.Parse(File.ReadAllText(tempPath))!["status"]!.GetValue<string>() == status.ToString())
            {
                FailStatusOnce = null;
                throw new IOException("Injected terminal latest-run write failure");
            }
            if (FailCreated && JsonNode.Parse(File.ReadAllText(tempPath))!["status"]!.GetValue<string>() == "Created")
                throw new IOException("Injected Created latest-run write failure");
            if (FailCollected && JsonNode.Parse(File.ReadAllText(tempPath))!["sessions"]!.AsArray().Count > 0)
                throw new IOException("Injected latest-run write failure");
            base.CommitSnapshot(tempPath, targetExists);
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
