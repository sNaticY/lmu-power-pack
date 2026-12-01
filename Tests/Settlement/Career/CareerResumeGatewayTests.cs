using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Career;

public sealed class CareerResumeGatewayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "career-resume-gateway-tests", Guid.NewGuid().ToString("N"));

    public CareerResumeGatewayTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ObservationRequiresExactRunExecutionBindingAndNeverWritesOrCallsBridge()
    {
        var fixture = await FixtureAsync(LmuRunStatus.Interrupted);
        var before = await fixture.Careers.LoadAsync(fixture.CareerId);
        var gateway = fixture.Gateway;

        var observation = await gateway.ObserveAsync(fixture.CareerId);

        Assert.Equal(CareerResumeObservationStatus.Interrupted, observation.Status);
        Assert.Equal(fixture.CareerId, observation.CareerId);
        Assert.Equal(fixture.Binding.AttemptId, observation.AttemptId);
        Assert.Equal("run-1", observation.RunId);
        Assert.Equal(LmuRunStatus.Interrupted, observation.RunStatus);
        Assert.True(observation.CanObserveOnly);
        Assert.False(observation.LoadingSupported);
        Assert.Contains("Loading requires a separate guarded confirmation", observation.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.Bridge.Calls);
        var after = await fixture.Careers.LoadAsync(fixture.CareerId);
        Assert.Equal(before!.Revision, after!.Revision);
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.ActiveExecution),
            OfficialCareerStore.PayloadFingerprint(after.ActiveExecution));
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.Verified),
            OfficialCareerStore.PayloadFingerprint(after.Verified));
    }

    [Fact]
    public async Task ReplacedRunAndMismatchedRunAreNotAdopted()
    {
        var fixture = await FixtureAsync(LmuRunStatus.AwaitingResult);

        await fixture.Runs.SaveAsync(Run(fixture.Execution, "other-run", LmuRunStatus.AwaitingResult));
        var replaced = await fixture.Gateway.ObserveAsync(fixture.CareerId);
        Assert.Equal(CareerResumeObservationStatus.LatestRunReplaced, replaced.Status);
        Assert.False(replaced.CanObserveOnly);
        Assert.Null(replaced.RunStatus);

        await fixture.Runs.SaveAsync(Run(fixture.Execution, "run-1", LmuRunStatus.AwaitingResult,
            trackAssetId: "not-the-frozen-track"));
        var mismatch = await fixture.Gateway.ObserveAsync(fixture.CareerId);
        Assert.Equal(CareerResumeObservationStatus.IdentityConflict, mismatch.Status);
        Assert.False(mismatch.CanObserveOnly);
        Assert.Null(mismatch.RunStatus);
        Assert.Equal(0, fixture.Bridge.Calls);
        Assert.Equal(fixture.Revision, (await fixture.Careers.LoadAsync(fixture.CareerId))!.Revision);
    }

    [Fact]
    public async Task ObservationUsesOneCoherentRunSnapshotEvenIfTheStoreWouldReturnAnother()
    {
        var fixture = await FixtureAsync(LmuRunStatus.AwaitingResult);
        var first = (await fixture.Runs.LoadAsync())!;
        var second = Run(fixture.Execution, "second-run", LmuRunStatus.Failed);
        var swapping = new SwappingRunStore(Path.Combine(_root, "swap-runs"), first, second);
        var coordinator = new LmuAutomationCoordinator(new CountingBridge(), new CountingLauncher(),
            new LmuSettingsStore(Path.Combine(_root, "swap-settings")), swapping,
            new LmuEvidenceStore(Path.Combine(_root, "swap-evidence")));
        var gateway = new CareerResumeGateway(new OfficialRunService(fixture.Careers, coordinator, swapping));

        var observation = await gateway.ObserveAsync(fixture.CareerId);

        Assert.Equal(CareerResumeObservationStatus.AwaitingResult, observation.Status);
        Assert.Equal("run-1", observation.RunId);
        Assert.Equal(LmuRunStatus.AwaitingResult, observation.RunStatus);
        Assert.True(observation.CanObserveOnly);
        Assert.Equal(1, swapping.LoadCalls);
    }

    [Fact]
    public async Task LoadReturnsExplicitUnsupportedWithZeroBridgeCallsEvenForAMatchingRun()
    {
        var fixture = await FixtureAsync(LmuRunStatus.AwaitingResult);

        var load = await fixture.Gateway.LoadAsync(fixture.CareerId);

        Assert.Equal(CareerResumeLoadStatus.Unsupported, load.Status);
        Assert.Contains("read-only gateway cannot load", load.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CareerResumeObservationStatus.AwaitingResult, load.Observation.Status);
        Assert.True(load.Observation.CanObserveOnly);
        Assert.False(load.Observation.LoadingSupported);
        Assert.Equal(0, fixture.Bridge.Calls);
        Assert.Equal(fixture.Revision, (await fixture.Careers.LoadAsync(fixture.CareerId))!.Revision);
    }

    private async Task<Fixture> FixtureAsync(LmuRunStatus runStatus)
    {
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var careerId = new CareerId("resume-career");
        var created = await careers.CreateAsync(careerId, Ownership.Empty);
        var eventId = new EventId("resume-event");
        var stageId = new StageId("resume-stage");
        var definition = new EventDefinition(eventId, "Resume", EventType.Single, LicenseGrade.R, 0, [],
            OwnershipRequirements.None,
            [new StageDefinition(stageId, "Race", []) { RaceInfo = new StageRaceInfo("Monza", "Race", 10) }], []);
        var entry = new OfficialEntryService(careers, new ContentCatalog([definition]));
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(careerId, eventId,
            [SessionKind.Qualifying, SessionKind.Race], "rules", created.Revision));
        var binding = bound.Binding;

        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        var request = new LmuWeekendSetupRequest("wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95,
            [
                LmuSessionDefaults.Session(SessionKind.Qualifying, TimeSpan.FromMinutes(5)),
                LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))
            ]);
        var setup = OfficialRunSetup.Capture(request);
        var requestedAt = DateTime.UtcNow;
        var execution = new OfficialRunExecution(binding.AttemptId, "run-1", requestedAt, setup,
            OfficialCareerStore.PayloadFingerprint(setup), LaunchIfNotRunning: false, Checkpoint: null);
        var boundSnapshot = await careers.LoadAsync(careerId);
        await careers.MutateAsync(careerId, boundSnapshot!.Revision, (current, _) => (current with
        {
            Career = current.Career with
            {
                Participation = current.Career.Participation.SetItem(binding.EventId, ParticipationState.InProgress),
                Stages = current.Career.Stages.SetItem(binding.StageId,
                    new StageRecord(ParticipationState.InProgress, ResultState.None))
            },
            ActiveExecution = execution,
            Revision = checked(current.Revision + 1)
        }, true), CancellationToken.None);

        var runs = new LmuRunStore(Path.Combine(_root, "runs"));
        var bridge = new CountingBridge();
        var coordinator = new LmuAutomationCoordinator(bridge, new CountingLauncher(),
            new LmuSettingsStore(Path.Combine(_root, "settings")), runs,
            new LmuEvidenceStore(Path.Combine(_root, "evidence")));
        var officialRuns = new OfficialRunService(careers, coordinator, runs);
        var gateway = new CareerResumeGateway(officialRuns);
        await runs.SaveAsync(Run(execution, "run-1", runStatus));
        var finalSnapshot = await careers.LoadAsync(careerId);
        return new Fixture(careers, careerId, binding, execution, runs, bridge, gateway,
            finalSnapshot!.Revision);
    }

    private static LmuRun Run(OfficialRunExecution execution, string runId, LmuRunStatus status,
        string? trackAssetId = null)
    {
        var install = Path.Combine(Path.GetTempPath(), "opencode", "career-resume-gateway-tests",
            Guid.NewGuid().ToString("N"), "install");
        return new LmuRun
        {
            RunId = runId,
            Status = status,
            CreatedAtUtc = execution.RequestedAtUtc,
            NotBeforeUtc = execution.RequestedAtUtc,
            Request = new LmuRunRequestSnapshot(
                execution.Setup.Season,
                trackAssetId ?? execution.Setup.TrackAssetId,
                execution.Setup.CarAssetId,
                execution.Setup.CarClass,
                execution.Setup.GridClasses.ToList(),
                execution.Setup.ParticipantCount,
                execution.Setup.AiDifficulty,
                execution.Setup.WearMultiplier,
                execution.Setup.Sessions.Select(s => new LmuRunSessionRequest(s.Kind, s.Length)).ToList()),
            ExpectedTrackNames = ["Monza"],
            InstallDirectory = install,
            ResultsRoot = LmuResultWatcher.ResultsDirectoryFor(install)
        };
    }

    private sealed record Fixture(
        OfficialCareerStore Careers,
        CareerId CareerId,
        OfficialAttemptBinding Binding,
        OfficialRunExecution Execution,
        LmuRunStore Runs,
        CountingBridge Bridge,
        CareerResumeGateway Gateway,
        long Revision);

    private sealed class SwappingRunStore : LmuRunStore
    {
        private readonly LmuRun _first;
        private readonly LmuRun _second;

        public SwappingRunStore(string directory, LmuRun first, LmuRun second) : base(directory)
        {
            _first = first;
            _second = second;
        }

        public int LoadCalls { get; private set; }

        public override Task<LmuRun?> LoadAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LoadCalls++;
            return Task.FromResult<LmuRun?>(LoadCalls == 1 ? _first : _second);
        }
    }

    private sealed class CountingBridge : ILmuBridge
    {
        public int Calls { get; private set; }
        public string SimulatorId => "LMU";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Resume observation must not probe LMU.");
        }
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Resume observation must not set up LMU.");
        }
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Resume observation must not collect LMU results.");
        }
    }

    private sealed class CountingLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string installDirectory) => null;
        public Task LaunchAsync(string installDirectory, CancellationToken ct) =>
            throw new InvalidOperationException("Resume observation must not launch LMU.");
    }
}
