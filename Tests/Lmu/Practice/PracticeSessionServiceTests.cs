using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Practice;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Lmu.Practice;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Tests.Lmu.Availability;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Lmu.Practice;

public sealed class PracticeSessionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "oneshot-tests", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public async Task DisabledCapabilityHasNoExternalEffects()
    {
        var h = await CreateAsync(enabled: false);
        var result = await Start(h.Service);
        Assert.Equal(PracticeSessionRunStatus.Blocked, result.Status);
        Assert.Empty(h.Http.Calls);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.Null(h.Service.Current);
    }

    [Fact]
    public async Task PublicConstructorCannotEnablePractice()
    {
        var h = await CreateAsync();
        using var service = new PracticeSessionService(h.Profile,
            h.Availability, h.Coordinator);
        Assert.False(service.IsEnabled);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(service)).Status);
        Assert.Empty(h.Http.Calls);
    }

    [Fact]
    public async Task SelectedCarIsVerifiedAndPassedOnlyWhenPracticeStarts()
    {
        const string selectedCar = "60_25_IRON3680959B";
        var h = await CreateAsync(availableCar: selectedCar);
        Assert.Empty(h.Http.Calls);
        Assert.Equal(0, h.Bridge.SetupCalls);

        var result = await h.Service.StartAsync(new(TimeSpan.FromMinutes(15), selectedCar, AiDifficulty: 83), TestEventContent.Content, TestProfile());

        Assert.Equal(PracticeSessionRunStatus.Completed, result.Status);
        Assert.Equal(selectedCar, result.Availability!.Request.CarAssetId);
        Assert.Equal(selectedCar, h.Bridge.Request!.CarAssetId);
        Assert.Equal(83, h.Bridge.Request.AiDifficulty);
        Assert.Equal(selectedCar, h.Bridge.Expectation!.CarAssetId);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    [Fact]
    public async Task SelectedCarWithoutLiveOwnershipDoesNotFallBackToMustang()
    {
        var h = await CreateAsync();
        var result = await h.Service.StartAsync(new(TimeSpan.FromMinutes(15), "not-owned-car"), TestEventContent.Content, TestProfile());
        Assert.Equal(PracticeSessionRunStatus.Blocked, result.Status);
        Assert.Equal(0, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task PlacementQualifyingPassesSoloIdealConditionsAndSelectedCarWithoutFormalWrites()
    {
        const string selectedCar = "60_25_IRON3680959B";
        var h = await CreateAsync(availableCar: selectedCar, sessionKind: SessionKind.Qualifying);
        var result = await h.Service.StartAsync(new(TimeSpan.FromMinutes(15), selectedCar, Solo: true), TestEventContent.Content, TestProfile());
        Assert.Equal(PracticeSessionRunStatus.Completed, result.Status);
        var request = h.Bridge.Request!;
        Assert.True(request.Solo);
        Assert.Equal(selectedCar, request.CarAssetId);
        var session = Assert.Single(request.Sessions);
        Assert.Equal(SessionKind.Qualifying, session.Kind);
        Assert.Equal(TimeSpan.FromMinutes(15), session.Length);
        Assert.Equal(LmuRaceStartTime.Afternoon, session.StartTime);
        Assert.All(session.Weather, n => { Assert.Equal(LmuSkyCover.Clear, n.Sky); Assert.Equal(0, n.RainChance); });
        Assert.Equal(new LmuRoadState(LmuTrackRubber.Natural, LmuStandingWater.Dry), session.Road);
        Assert.False(File.Exists(h.Runs.FilePath));
        Assert.Empty(await h.Careers.LoadAllAsync());
    }

    [Fact]
    public async Task EmptyPlacementResultRaisesExplicitNoticeAndKeepsCareerPending()
    {
        var h = await CreateAsync(sessionKind: SessionKind.Qualifying);
        var careers = new OfficialCareerCoordinator(h.Careers, TestContentSource.Instance,
            h.Availability, new LMUPowerPack.Settlement.OfficialRunService(h.Careers, h.Coordinator, h.Runs),
            new LMUPowerPack.Settlement.OfficialQualifyingEndService(h.Careers, new LmuEvidenceStore(_root)),
            CareerCapabilities.IsolatedTest);
        var created = await careers.CreateCareerAsync(Guid.NewGuid(), "Pending driver");
        var path = Path.Combine(_root, "empty-qualifying.xml");
        await File.WriteAllTextAsync(path, """
            <rFactorXML><RaceResults><TimeString>2026/11/04 14:00:00</TimeString>
            <Qualify><Minutes>15</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
            <Position>1</Position><FinishStatus>DNF</FinishStatus><Laps>0</Laps>
            </Driver><Stream></Stream></Qualify></RaceResults></rFactorXML>
            """);
        var bytes = await File.ReadAllBytesAsync(path);
        h.Bridge.Await = (_, _) => Task.FromResult(new LmuCollectedSession(new(1, true, 0, []), [],
            new(path, bytes.Length, File.GetLastWriteTimeUtc(path),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), "test", "Qualify", DateTime.UtcNow)));
        var placementContent = PlacementContent.ForTest(TestEventContent.Content,
            new(TestEventContent.TrackAssetId, "TEST_SCENE", "Monza_2023/1.31/layoutMonza.mas"));
        var installRoot = Path.Combine(_root, "lm-install");
        var trackDirectory = Path.Combine(installRoot, "Installed", "Locations", "Monza_2023", "1.31");
        Directory.CreateDirectory(trackDirectory);
        await File.WriteAllTextAsync(Path.Combine(trackDirectory, "layoutMonza.mas"), "fake");
        var placementProfile = new ProfileSource(TestProfile() with
        {
            SaveRoot = Path.Combine(installRoot, "UserData", "saves")
        });
        await using var placement = new LMUPowerPack.App.Ui.Career.PlacementSessionService(h.Service, careers,
            placementContent, placementProfile, Path.Combine(_root, "no-override.json"));
        await placement.StartAsync(created.CareerId!.Value, TestEventContent.CarAssetId, default);
        Assert.True(placement.HasNoValidLap);
        Assert.Equal(1, placement.NoValidLapNoticeVersion);
        await placement.ReadResultAsync();
        Assert.Equal(2, placement.NoValidLapNoticeVersion);
        var snapshot = (await h.Careers.LoadAsync(created.CareerId.Value))!;
        Assert.Null(snapshot.Entry!.InitialAi);
        Assert.Null(snapshot.ActiveBinding);
        Assert.Empty(snapshot.SafetyLedger);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    [Fact]
    public async Task PracticeOnlyNeverLaunchesArchivesOrWritesEitherRunDomain()
    {
        var h = await CreateAsync();
        var transitions = new List<LmuRun>();
        h.Service.Changed += (_, run) => transitions.Add(run);
        var result = await Start(h.Service);
        Assert.Equal(PracticeSessionRunStatus.Completed, result.Status);
        Assert.Contains(transitions, r => r.Status == LmuRunStatus.AwaitingResult);
        var request = h.Bridge.Request!;
        Assert.Equal(TestEventContent.SeasonId, request.Season);
        Assert.Equal(TestEventContent.TrackAssetId, request.TrackAssetId);
        Assert.Equal(TestEventContent.CarAssetId, request.CarAssetId);
        Assert.Equal(SessionKind.Practice, Assert.Single(request.Sessions).Kind);
        Assert.Equal(TimeSpan.FromMinutes(30), request.Sessions[0].Length);
        Assert.Equal(95, request.AiDifficulty);
        Assert.Equal(SessionKind.Practice, h.Bridge.Expectation!.Kind);
        Assert.Null(Assert.Single(result.Run!.Sessions).Evidence);
        Assert.False(h.Service.IsBusy);
        Assert.False(File.Exists(h.Runs.FilePath));
        Assert.Empty(await h.Careers.LoadAllAsync());
        Assert.Equal(["lmu-operation.lock"], Directory.GetFiles(h.Runs.DirectoryPath, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        // Recomposition cannot restore a Practice run and does not inspect legacy practice files.
        var legacy = Path.Combine(h.Runs.DirectoryPath, "practice", "practice-run.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, "invalid obsolete data");
        var next = await CreateAsync();
        Assert.Null(next.Service.Current);
        Assert.Equal(PracticeSessionRunStatus.Completed, (await Start(next.Service)).Status);
        Assert.Equal("invalid obsolete data", await File.ReadAllTextAsync(legacy));
    }

    [Fact]
    public async Task FailedLiveOwnershipHasZeroExecution()
    {
        var h = await CreateAsync(owned: false);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAndDisposeDuringPreflightHaveNoSetupEffect(bool dispose)
    {
        var availability = new BlockingAvailability();
        var h = await CreateAsync(availabilityOverride: availability);
        var start = Start(h.Service);
        await availability.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Service.IsBusy);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        if (dispose) h.Service.Dispose(); else await h.Service.CancelAsync();
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await start).Status);
        Assert.False(h.Service.IsBusy);
        Assert.Equal(0, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task CancellationReleasesOnlyMemoryAndLiveLease()
    {
        var h = await CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Bridge.Await = async (_, ct) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return Collected(); };
        var start = Start(h.Service);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Service.CancelAsync();
        var result = await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PracticeSessionRunStatus.Failed, result.Status);
        Assert.Contains("cancelled", result.Reason);
        Assert.False(h.Service.IsBusy);
        Assert.False(File.Exists(h.Runs.FilePath));
        h.Bridge.Await = (_, _) => Task.FromResult(Collected());
        Assert.Equal(PracticeSessionRunStatus.Completed, (await Start(h.Service)).Status);
        await h.Service.CancelAsync();
        h.Service.Dispose();
        h.Service.Dispose();
    }

    [Fact]
    public async Task AsyncDisposeCancelsAndWaitsForAnInFlightPreflight()
    {
        var availability = new BlockingAvailability();
        var h = await CreateAsync(availabilityOverride: availability);
        var start = Start(h.Service);
        await availability.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = h.Service.DisposeAsync().AsTask();
        var second = h.Service.DisposeAsync().AsTask();
        Assert.Same(first, second);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(h.Service.IsBusy);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await start).Status);
        Assert.Equal(0, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task DelayedCancelCannotReachSuccessor()
    {
        var h = await CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<LmuCollectedSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Bridge.Await = (_, _) => { entered.SetResult(); return finish.Task; };
        var control = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.ControlDrainBarrier = () => { control.SetResult(); return drain.Task; };
        var first = Start(h.Service);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancel = h.Service.CancelAsync();
        await control.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finish.SetResult(Collected());
        Assert.Equal(PracticeSessionRunStatus.Completed, (await first).Status);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        drain.SetResult();
        await cancel;
        h.Bridge.Await = (_, _) => Task.FromResult(Collected());
        Assert.Equal(PracticeSessionRunStatus.Completed, (await Start(h.Service)).Status);
    }

    [Fact]
    public async Task FormalRunIsProtectedAndNeverRewritten()
    {
        var h = await CreateAsync();
        var now = DateTime.UtcNow;
        await h.Runs.SaveAsync(new LmuRun { RunId = "formal", Status = LmuRunStatus.Interrupted,
            CreatedAtUtc = now, NotBeforeUtc = now,
            InstallDirectory = Path.Combine(_root, "install"),
            ResultsRoot = LmuResultWatcher.ResultsDirectoryFor(Path.Combine(_root, "install")),
            Request = new("wec2025", "track", "car", "LMGT3", ["GT3"], 20, 95, 1,
                [new(SessionKind.Race, TimeSpan.FromMinutes(10))]) });
        var before = await File.ReadAllBytesAsync(h.Runs.FilePath);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        Assert.Empty(h.Http.Calls);
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Runs.FilePath));
    }

    [Fact]
    public async Task SharedLeaseRejectsPracticeWithoutSetup()
    {
        var h = await CreateAsync();
        Directory.CreateDirectory(h.Runs.DirectoryPath);
        using var lease = new FileStream(Path.Combine(h.Runs.DirectoryPath, "lmu-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    [Fact]
    public async Task ActiveFormalAttemptWithoutRunIsPreserved()
    {
        var h = await CreateAsync();
        var career = await h.Careers.CreateAsync(new CareerId("protected"), Ownership.Empty);
        var eventId = new EventId("protected-event");
        var definition = new EventDefinition(eventId, "Exclusion", EventType.Single, LicenseGrade.R, 0, [],
            OwnershipRequirements.None,
            [new StageDefinition(new StageId("race"), "Race", []) { RaceInfo = new StageRaceInfo("Monza", "Race", 10) }], []);
        var entry = new LMUPowerPack.Settlement.OfficialEntryService(h.Careers, new ContentCatalog([definition]));
        Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(career.Career.Id,
            eventId, [SessionKind.Qualifying, SessionKind.Race], "rules", career.Revision));
        var before = await h.Careers.LoadAsync(career.Career.Id);
        var path = Assert.Single(Directory.GetFiles(h.Careers.DirectoryPath, "*.json", SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal(PracticeSessionRunStatus.Blocked, (await Start(h.Service)).Status);
        var after = await h.Careers.LoadAsync(career.Career.Id);
        Assert.Equal(before!.Revision, after!.Revision);
        Assert.Equal(before.ActiveBinding!.AttemptId, after.ActiveBinding!.AttemptId);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Empty(h.Http.Calls);
        Assert.Equal(0, h.Bridge.SetupCalls);
    }

    [Fact]
    public async Task ExpiredOwnershipProofIsRejectedUnderLease()
    {
        var h = await CreateAsync();
        var captured = DateTimeOffset.UtcNow;
        var availability = new LmuAvailabilityService(h.Http, () => captured);
        var calls = 0;
        using var service = new PracticeSessionService(h.Profile,
            availability, h.Coordinator, CareerCapabilities.IsolatedTest,
            utcNow: () => ++calls == 1 ? captured : captured.AddMinutes(3));
        var result = await Start(service);
        Assert.Equal(PracticeSessionRunStatus.Blocked, result.Status);
        Assert.Contains("expired", result.Reason);
        Assert.Equal(0, h.Bridge.SetupCalls);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    [Fact]
    public async Task SetupFailureIsNotReportedAsEffectFreeBlocked()
    {
        var h = await CreateAsync();
        h.Bridge.FailSetup = true;
        Assert.Equal(PracticeSessionRunStatus.Failed, (await Start(h.Service)).Status);
        Assert.False(File.Exists(h.Runs.FilePath));
    }

    private static Task<PracticeSessionRunResult> Start(PracticeSessionService service) =>
        service.StartAsync(new(TimeSpan.FromMinutes(30)), TestEventContent.Content, TestProfile());

    private static DispatchProfile TestProfile() => new(
        DispatchProfile.Version,
        new(TestEventContent.TrackAssetId, TestEventContent.CarAssetId,
            FactsTestData.TrackData, "REVIEWED_SCENE", TestEventContent.CarAssetId + ".VEH", "test"),
        Path.Combine(Path.GetTempPath(), "opencode", "practice-saves"),
        "Player", [], ImmutableDictionary<string, LmuSessionPhase>.Empty);

    private async Task<Harness> CreateAsync(bool enabled = true, bool owned = true, ILmuAvailabilityVerifier? availabilityOverride = null,
        string? availableCar = null, SessionKind sessionKind = SessionKind.Practice)
    {
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake");
        var settings = new LmuSettingsStore(Path.Combine(_root, "settings"));
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with { InstallDirectory = install, AutoLaunch = true });
        var runs = new LmuRunStore(Path.Combine(_root, "formal"));
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var bridge = new Bridge();
        var responses = LmuAvailabilityTestData.ValidResponses();
        if (availableCar is not null) responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200,
            $"[{{\"id\":\"{availableCar}\",\"isOwned\":true,\"fullPathTree\":\"WEC 2025, GT3, Mercedes-AMG LMGT3\"}}]");
        if (!owned) responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200,
            "[{\"id\":\"77_25_PROT3E1A7C40\",\"isOwned\":false}]");
        var http = new ScriptedAvailabilityHttp(responses);
        var availability = availabilityOverride ?? new LmuAvailabilityService(http);
        var profile = new ProfileSource(new(DispatchProfile.Version,
            new(TestEventContent.TrackAssetId, TestEventContent.CarAssetId,
                FactsTestData.TrackData, "REVIEWED_SCENE", TestEventContent.CarAssetId + ".VEH", "test"),
            Path.Combine(_root, "saves"), "Player", [], ImmutableDictionary<string, LmuSessionPhase>.Empty));
        var coordinator = new LmuAutomationCoordinator(bridge, new Launcher(), settings, runs,
            new LmuEvidenceStore(runs.DirectoryPath), null, Path.Combine(runs.DirectoryPath, "lmu-operation.lock"),
            ct => PracticeSessionGuards.CheckFormalActiveAsync(runs, careers, ct), TimeSpan.FromMilliseconds(100));
        var service = new PracticeSessionService(profile, availability,
            coordinator, enabled ? CareerCapabilities.IsolatedTest : CareerCapabilities.Current,
            ct => PracticeSessionGuards.CheckFormalActiveAsync(runs, careers, ct), sessionKind: sessionKind);
        return new(service, coordinator, profile, availability, http, bridge, runs, careers);
    }

    private sealed record Harness(PracticeSessionService Service, LmuAutomationCoordinator Coordinator,
        ProfileSource Profile, ILmuAvailabilityVerifier Availability, ScriptedAvailabilityHttp Http,
        Bridge Bridge, LmuRunStore Runs, OfficialCareerStore Careers);
    private sealed class ProfileSource(DispatchProfile profile) : IDispatchProfileSource
    { public DispatchProfile? Current => profile; public string Reason => "test"; }
    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => throw new InvalidOperationException("No launch allowed");
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => throw new InvalidOperationException("No launch allowed");
    }
    private static LmuCollectedSession Collected() => new(new LmuSessionResult(4, false, 0, []), [],
        new LmuEvidenceFile("not-archived.xml", 0, DateTime.UtcNow, "unused", "1", "Practice1", DateTime.UtcNow));
    private sealed class Bridge : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public int SetupCalls { get; private set; }
        public bool FailSetup { get; set; }
        public LmuWeekendSetupRequest? Request { get; private set; }
        public LmuSessionExpectation? Expectation { get; private set; }
        public Func<LmuSessionExpectation, CancellationToken, Task<LmuCollectedSession>> Await { get; set; } = (_, _) => Task.FromResult(Collected());
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) => throw new InvalidOperationException("No probe required");
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct)
        {
            SetupCalls++; Request = request;
            if (FailSetup) throw new InvalidOperationException("setup uncertainty");
            return Task.FromResult(new LmuWeekendSetupReport(true, [new("Setup", true, "ok")],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(n => new LmuSettingCheck(n, "x", "x", LmuCheckStatus.Verified)).ToArray(), ["Monza"]));
        }
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct)
        { Expectation = expectation; return Await(expectation, ct); }
    }
    private sealed class BlockingAvailability : ILmuAvailabilityVerifier
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<LmuAvailabilitySnapshot> VerifyPreDispatchAsync(LmuAvailabilityRequest request, CancellationToken ct = default)
        { Started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }
        public Task<LmuAvailabilitySnapshot> VerifyEnrollmentAsync(LmuAvailabilityRequest request, CancellationToken ct = default) => throw new InvalidOperationException();
    }
}
