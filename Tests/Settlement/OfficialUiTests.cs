using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Official;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "official-ui-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record Harness(OfficialFixtureRuntime Fixture, OfficialCareerStore Careers,
        LmuRunStore Runs, LmuEvidenceStore Evidence, IOfficialContentSource Content,
        OfficialUiOperations Operations, OfficialSessionController Controller, OfficialEntryService Entry,
        OfficialRunService RunService, OfficialFinalityService Finality);

    private async Task<Harness> CreateAsync(bool fixture = true, OfficialCareerStore? store = null)
    {
        Directory.CreateDirectory(_root);
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = new OfficialFixtureRuntime(Path.Combine(root, "fixture"));
        runtime.EnsureScaffolding();
        var settings = new LmuSettingsStore(runtime.RuntimeDirectory);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = runtime.InstallDirectory
        });
        var careers = store ?? new OfficialCareerStore(Path.Combine(root, "careers"));
        var runs = new LmuRunStore(runtime.RuntimeDirectory);
        var evidence = new LmuEvidenceStore(runtime.RuntimeDirectory);
        var coordinator = new LmuAutomationCoordinator(runtime, new OfficialFixtureRuntime.Launcher(), settings,
            runs, evidence, TimeSpan.FromSeconds(2));
        IOfficialContentSource content = fixture
            ? new IntegrationFixtureContentSource(SyntheticFixture.BuildCatalog())
            : new UnconfiguredOfficialContentSource();
        IOfficialFixtureActions actions = fixture
            ? runtime
            : new UnavailableOfficialFixtureActions();
        var entry = new OfficialEntryService(careers, content.Resolve().Catalog);
        var runService = new OfficialRunService(careers, coordinator, runs);
        var finality = new OfficialFinalityService(careers, evidence);
        var operations = new OfficialUiOperations(careers, entry, runService, finality, content, actions,
            reviews: new OfficialReviewService(careers, evidence));
        var controller = new OfficialSessionController(operations, actions);
        return new(runtime, careers, runs, evidence, content, operations, controller, entry, runService, finality);
    }

    private static async Task<OfficialUiState> StartAsync(OfficialSessionController controller, Func<bool> action)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, EventArgs args)
        {
            if (!controller.IsBusy) completion.TrySetResult(true);
        }
        controller.Changed += Handler;
        try
        {
            Assert.True(action(), "the operation was refused before it started");
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            controller.Changed -= Handler;
        }
        return controller.State;
    }

    private static async Task<OfficialUiState> LoadAsync(OfficialSessionController controller) =>
        await StartAsync(controller, () =>
        {
            _ = controller.LoadAsync();
            return true;
        });

    private static EventId FixtureEvent => SyntheticFixture.Rookie;

    private sealed class DeniedHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("Composition/read projections must not send HTTP.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompositionResolvesEveryOfficialServiceWithUnconfiguredProductionContent(bool productionEnabled)
    {
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new LmuSettingsStore(root));
        services.AddSingleton(new LmuRunStore(root));
        services.AddSingleton(new LmuEvidenceStore(root));
        services.AddSingleton<ILmuGameLauncher, LmuGameLauncher>();
        services.AddSingleton<ILmuBridge, UnavailableBridge>();
        services.AddSingleton(new LmuRestClient(new HttpClient(new DeniedHttpHandler())
            { BaseAddress = new Uri("http://offline.invalid") }));
        services.AddSingleton<LmuAutomationCoordinator>();
        services.AddOfficialSettlementServices(new OfficialCareerStore(root),
            new UnconfiguredOfficialContentSource(), new UnavailableOfficialFixtureActions(),
            Path.Combine(root, "missing-profile.json"),
            productionEnabled ? CareerCapabilities.Production : CareerCapabilities.Current);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.NotNull(provider.GetRequiredService<OfficialCareerStore>());
        Assert.NotNull(provider.GetRequiredService<OfficialEntryService>());
        Assert.NotNull(provider.GetRequiredService<OfficialRunService>());
        Assert.NotNull(provider.GetRequiredService<OfficialReviewService>());
        Assert.NotNull(provider.GetRequiredService<OfficialFinalityService>());
        Assert.NotNull(provider.GetRequiredService<IOfficialUiOperations>());
        Assert.NotNull(provider.GetRequiredService<OfficialSessionController>());
        Assert.NotNull(provider.GetRequiredService<OfficialSettlementService>());
        Assert.NotNull(provider.GetRequiredService<LMUPowerPack.App.Ui.Career.CareerSessionController>());
        Assert.IsType<LMUPowerPack.Lmu.Lifecycle.UnsupportedSessionLifecycleObserver>(
            provider.GetRequiredService<LMUPowerPack.Lmu.Lifecycle.ILmuSessionLifecycleObserver>());
        var coordinator = provider.GetRequiredService<LMUPowerPack.Settlement.Career.OfficialCareerCoordinator>();
        var workspace = await coordinator.LoadAsync();
        Assert.Equal(productionEnabled, workspace.Capabilities.DispatchEnabled);
        Assert.Equal(productionEnabled, workspace.Capabilities.SettlementEnabled);
        Assert.Equal(productionEnabled, provider.GetRequiredService<OfficialSaveLoadService>().IsEnabled);
        Assert.Null(provider.GetRequiredService<IDispatchProfileSource>().Current);
        var content = provider.GetRequiredService<IOfficialContentSource>().Resolve();
        Assert.False(content.IsConfigured);
        Assert.Empty(content.Events);
        Assert.Contains("not configured", content.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettlementRegistrationExplicitlyInjectsTheRegisteredTelemetryReader()
    {
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new LmuSettingsStore(root));
        services.AddSingleton(new LmuRunStore(root));
        services.AddSingleton(new LmuEvidenceStore(root));
        services.AddSingleton<ILmuGameLauncher, LmuGameLauncher>();
        services.AddSingleton<ILmuBridge, UnavailableBridge>();
        services.AddSingleton(new LmuRestClient(new HttpClient(new DeniedHttpHandler())
            { BaseAddress = new Uri("http://offline.invalid") }));
        services.AddSingleton<LmuAutomationCoordinator>();
        var reader = new StubTelemetryReader();
        services.AddSingleton<ITelemetryGoalProofReader>(reader);
        services.AddOfficialSettlementServices(new OfficialCareerStore(root),
            new UnconfiguredOfficialContentSource(), new UnavailableOfficialFixtureActions(),
            Path.Combine(root, "missing-profile.json"));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.Same(reader, provider.GetRequiredService<OfficialSettlementService>().TelemetryProofReader);
    }

    private sealed class StubTelemetryReader : ITelemetryGoalProofReader
    {
        public Task<TelemetryGoalProof?> ReadAsync(TelemetryGoalProofRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult<TelemetryGoalProof?>(null);
    }

    [Fact]
    public async Task ProductionContentIsUnconfiguredAndEveryOfficialActionIsRefused()
    {
        var harness = await CreateAsync(fixture: false);
        var state = await LoadAsync(harness.Controller);
        Assert.False(state.Workspace!.Content.IsConfigured);
        Assert.Empty(state.Workspace.Careers);

        state = await StartAsync(harness.Controller, harness.Controller.CreateCareer);
        Assert.Contains("not configured", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(state.Workspace!.Careers);

        state = await StartAsync(harness.Controller, () => harness.Controller.StartEligible(false));
        Assert.Contains("Select or create a formal career", state.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.Careers.LoadAllAsync());
    }

    [Fact]
    public async Task DuplicateClicksAreRefusedWhileBusyAndShutdownEndsTheLifetime()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new BlockingOperations(gate.Task);
        var fixture = new UnavailableOfficialFixtureActions();
        var controller = new OfficialSessionController(operations, fixture);

        var first = controller.CreateCareer();
        Assert.True(first);
        Assert.True(controller.IsBusy);
        Assert.Equal("create", controller.State.BusyOperation);
        Assert.False(controller.CreateCareer(), "a duplicate click must be refused while busy");
        Assert.True(controller.LoadAsync().IsCompletedSuccessfully,
            "a load issued while busy must be refused without waiting");

        gate.SetResult(true);
        await controller.ShutdownAsync();
        Assert.False(controller.IsBusy);
        Assert.Equal(1, operations.Calls);
        Assert.False(controller.CreateCareer(), "a disposed controller must refuse new work");
    }

    [Fact]
    public async Task CancelLoadingReleasesTheControllerAndAllowsTheNextOperation()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controller = new OfficialSessionController(new BlockingOperations(gate.Task),
            new UnavailableOfficialFixtureActions());
        var career = new CareerId("load-test");
        await controller.SelectCareerAsync(career);
        Assert.True(controller.ContinueWeekend(career, new AttemptId("attempt")));
        Assert.True(controller.IsLoading);
        await controller.CancelLoadingAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(controller.IsBusy);
        Assert.False(controller.IsLoading);
        Assert.Empty(controller.Error);
        gate.SetResult(true);
        await StartAsync(controller, controller.CreateCareer);
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public async Task ShutdownCancelsTheInFlightOperation()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new OfficialSessionController(new BlockingOperations(gate.Task),
            new UnavailableOfficialFixtureActions());
        Assert.True(controller.CreateCareer());
        var shutdown = controller.ShutdownAsync();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(controller.IsBusy);
        Assert.Contains("cancelled", controller.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, controller.Error);
        gate.SetResult(true);
    }

    [Fact]
    public async Task RepeatedShutdownSharesOneTaskAndStopsAcceptingWork()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new OfficialSessionController(new BlockingOperations(gate.Task),
            new UnavailableOfficialFixtureActions());
        Assert.True(controller.CreateCareer());
        var first = controller.ShutdownAsync();
        var second = controller.ShutdownAsync();
        Assert.Same(first, second);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(controller.CreateCareer());
        await controller.DisposeAsync();
        gate.SetResult(true);
    }

    [Fact]
    public async Task ErrorsAreSurfacedVerbatimWithoutASuccessMessage()
    {
        var operations = new ThrowingOperations();
        var controller = new OfficialSessionController(operations, new UnavailableOfficialFixtureActions());
        await StartAsync(controller, controller.CreateCareer);
        Assert.Contains("simulated boundary failure", controller.Error, StringComparison.Ordinal);
        Assert.Equal(string.Empty, controller.Message);
        Assert.False(controller.IsBusy);
        controller.Dispose();
    }

    [Fact]
    public async Task FixtureFlowStoresFinalityWithoutRewardsOrLedger()
    {
        var harness = await CreateAsync();
        var state = await LoadAsync(harness.Controller);
        Assert.True(state.Workspace!.Content.IsIntegrationFixture);
        Assert.Equal(IntegrationFixtureContentSource.ReasonText, state.Workspace.Content.Reason);

        state = await StartAsync(harness.Controller, harness.Controller.CreateCareer);
        var careerId = Assert.Single(state.Workspace!.Careers).CareerId;
        Assert.NotNull(state.Workspace.SelectedCareerId);

        state = await StartAsync(harness.Controller, () => harness.Controller.BeginAttempt(FixtureEvent, [SessionKind.Race]));
        var binding = state.Workspace!.Binding;
        Assert.NotNull(binding);
        Assert.Equal(careerId, binding!.CareerId);

        state = await StartAsync(harness.Controller, () => harness.Controller.StartEligible(false));
        Assert.True(state.Workspace!.ExecutionReserved);
        Assert.NotEmpty(state.Workspace.Checkpoint);
        Assert.Equal(LmuRunStatus.PendingReview, state.Workspace.RunStatus);
        Assert.Contains("PendingReview", state.Message, StringComparison.Ordinal);

        state = await StartAsync(harness.Controller, harness.Controller.WriteFixtureSave);
        Assert.Contains("fixture sandbox", state.Message, StringComparison.OrdinalIgnoreCase);

        state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        var sessionId = binding.Sessions.Single(session => session.Kind == SessionKind.Race).SessionId;
        var match = state.Workspace!.MatchFor(sessionId);
        Assert.NotNull(match);
        Assert.True(match!.CanSaveProgress, match.Reason);

        state = await StartAsync(harness.Controller, () =>
            harness.Controller.DecideSave(sessionId, OfficialSaveDecisionKind.SaveProgress, "pause before the break"));
        Assert.Equal(OfficialSaveDecisionKind.SaveProgress, state.Workspace!.DecisionFor(sessionId)?.Decision);

        state = await StartAsync(harness.Controller, () => harness.Controller.BeginObservation(sessionId));
        Assert.Single(state.Workspace!.Observations);

        state = await StartAsync(harness.Controller, harness.Controller.WriteFixtureResult);
        state = await StartAsync(harness.Controller, () => harness.Controller.CaptureResume(sessionId));
        var branch = state.Workspace!.BranchFor(sessionId);
        Assert.NotNull(branch);
        Assert.True(branch!.SafetyFactsReady, "the merged branch should carry P1 safety facts");

        state = await StartAsync(harness.Controller, () => harness.Controller.AssessFinality(sessionId));
        var finality = state.Workspace!.FinalityFor(sessionId);
        Assert.NotNull(finality);
        Assert.Equal("Finished Normally", finality!.FinishStatus);
        Assert.True(finality.FromResumeBranch);
        Assert.Contains("no ledger", state.Message, StringComparison.OrdinalIgnoreCase);

        var snapshot = (await harness.Careers.LoadAsync(careerId))!;
        Assert.Empty(snapshot.SafetyLedger);
        Assert.Empty(snapshot.Settlements);
        Assert.Empty(snapshot.Career.ClaimedGoals);
        Assert.Equal(2.5m, snapshot.Safety.GradeScore);
        Assert.Equal(ParticipationState.InProgress, snapshot.Career.Participation[binding.EventId]);
    }

    [Fact]
    public async Task MissingSaveDisablesSaveProgressAndOnlyFinalDnfRemains()
    {
        var harness = await CreateAsync();
        await StartupToCheckpointAsync(harness);
        var state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        var workspace = state.Workspace!;
        var sessionId = workspace.Binding!.Sessions.Single().SessionId;
        var match = workspace.MatchFor(sessionId)!;
        Assert.False(match.CanSaveProgress);
        Assert.True(match.CanConfirmFinalDnf);
        Assert.Contains("no eligible mid-session save", match.Reason, StringComparison.OrdinalIgnoreCase);

        state = await StartAsync(harness.Controller, () =>
            harness.Controller.DecideSave(sessionId, OfficialSaveDecisionKind.SaveProgress, "not allowed"));
        Assert.Contains("SaveProgress requires", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(state.Workspace!.DecisionFor(sessionId));

        state = await StartAsync(harness.Controller, () =>
            harness.Controller.DecideSave(sessionId, OfficialSaveDecisionKind.FinalDnf, "user confirmed DNF"));
        Assert.Equal(OfficialSaveDecisionKind.FinalDnf, state.Workspace!.DecisionFor(sessionId)?.Decision);

        state = await StartAsync(harness.Controller, () => harness.Controller.AssessFinality(sessionId));
        Assert.Contains("FinalDnf", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(state.Workspace!.FinalityFor(sessionId));
    }

    [Fact]
    public async Task UnreadableSaveDisablesBothDecisionsWithTheReasonShown()
    {
        var harness = await CreateAsync();
        await StartupToCheckpointAsync(harness);
        var bad = Path.Combine(harness.Fixture.SaveRoot, "Race Weekend Saves", "corrupt.json");
        await File.WriteAllTextAsync(bad, "not a save envelope");
        File.SetLastWriteTimeUtc(bad, DateTime.UtcNow);

        var state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        var match = state.Workspace!.MatchFor(state.Workspace.Binding!.Sessions.Single().SessionId)!;
        Assert.Equal("Corrupt", match.Outcome);
        Assert.False(match.CanSaveProgress);
        Assert.False(match.CanConfirmFinalDnf);
        Assert.False(string.IsNullOrWhiteSpace(match.Reason));
    }

    [Fact]
    public async Task RetriedRefreshReusesItsRequestIdAfterAPostCommitFailure()
    {
        var store = new FlakyStore(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(store.DirectoryPath);
        var harness = await CreateAsync(store: store);
        await StartupToCheckpointAsync(harness);
        await StartAsync(harness.Controller, harness.Controller.WriteFixtureSave);

        store.Armed = true;
        var state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        Assert.Contains("failed", state.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Single((await harness.Careers.LoadAsync(state.Workspace!.SelectedCareerId!.Value))!.Finality!.Refreshes);

        state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        Assert.Contains("already has this exact receipt", state.Message, StringComparison.OrdinalIgnoreCase);
        var refreshed = (await harness.Careers.LoadAsync(state.Workspace!.SelectedCareerId!.Value))!;
        Assert.Single(refreshed.Finality!.Refreshes);
    }

    private static async Task StartupToCheckpointAsync(Harness harness)
    {
        await LoadAsync(harness.Controller);
        await StartAsync(harness.Controller, harness.Controller.CreateCareer);
        await StartAsync(harness.Controller, () => harness.Controller.BeginAttempt(FixtureEvent, [SessionKind.Race]));
        var state = await StartAsync(harness.Controller, () => harness.Controller.StartEligible(false));
        Assert.True(state.Workspace!.ExecutionReserved);
    }

    [Theory]
    [InlineData(OfficialReviewDecisionKind.AcceptAnomalies)]
    [InlineData(OfficialReviewDecisionKind.Reject)]
    public async Task ReviewUiPinsEvidenceRequiresReasonAndConfirmationAndNeverAwards(OfficialReviewDecisionKind kind)
    {
        var h = await CreateAsync();
        await StartupToCheckpointAsync(h);
        var state = await StartAsync(h.Controller, h.Controller.VerifyReviews);
        Assert.Empty(state.Error);
        var workspace = state.Workspace!;
        var review = Assert.Single(workspace.Reviews);
        Assert.NotNull(review.Evaluation);
        Assert.NotEmpty(review.Evaluation.Issues);
        var calls = new List<OfficialReviewDecisionRequest>();
#pragma warning disable BL0005
        var panel = new LMUPowerPack.App.Components.OfficialReviewPanel
        {
            Workspace = workspace,
            OnDecide = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<OfficialReviewDecisionRequest>(new object(),
                (OfficialReviewDecisionRequest request) => calls.Add(request))
        };
        panel.Ask(review.Id, kind);
        await panel.Confirm();
        Assert.Empty(calls);
        panel.Ask(review.Id, kind);
        panel.reason = "explicit audit reason";
        panel.Busy = true;
        await panel.Confirm();
        Assert.Empty(calls);
        panel.Busy = false;
        panel.Ask(review.Id, kind);
        panel.reason = "explicit audit reason";
        panel.Workspace = workspace with { Revision = workspace.Revision + 1 };
        await panel.Confirm();
        Assert.Empty(calls);
        panel.Workspace = workspace;
        panel.Ask(review.Id, kind);
        panel.reason = "explicit audit reason";
        Assert.Empty(calls);
        await panel.Confirm();
        await panel.Confirm();
#pragma warning restore BL0005
        var request = Assert.Single(calls);
        Assert.Equal(review.Evaluation.Fingerprint, request.EvaluationFingerprint);
        Assert.Equal(workspace.Revision, request.SnapshotRevision);
        state = await StartAsync(h.Controller, () => h.Controller.DecideReview(workspace.SelectedCareerId!.Value, request));
        Assert.Empty(state.Error);
        Assert.Equal(kind, Assert.Single(Assert.Single(state.Workspace!.Reviews).Decisions).Kind);
        // Exact replay after a lost response is handled by the evidence-bound service receipt.
        state = await StartAsync(h.Controller, () => h.Controller.DecideReview(workspace.SelectedCareerId!.Value, request));
        Assert.Empty(state.Error);
        Assert.Single(Assert.Single(state.Workspace!.Reviews).Decisions);
        var snapshot = (await h.Careers.LoadAsync(workspace.SelectedCareerId!.Value))!;
        Assert.Empty(snapshot.Settlements);
        Assert.Empty(snapshot.SafetyLedger);
        Assert.Empty(snapshot.Career.ClaimedGoals);
        Assert.NotNull(snapshot.ActiveBinding);
        Assert.Equal(2.5m, snapshot.Safety.GradeScore);
    }

    [Fact]
    public async Task NativeRecoveryActionsFollowTheBoundSaveBaselineBranchAndFinalitySequence()
    {
        var h = await CreateAsync();
        await StartupToCheckpointAsync(h);
        await StartAsync(h.Controller, h.Controller.WriteFixtureSave);
        var state = await StartAsync(h.Controller, h.Controller.RefreshSaves);
        var id = state.Workspace!.Binding!.Sessions.Single().SessionId;
        Assert.False(state.Workspace.ActionsFor(id).CanObserve);
        Assert.False(state.Workspace.ActionsFor(id).CanCapture);
        Assert.False(state.Workspace.ActionsFor(id).CanLoad);
        state = await StartAsync(h.Controller, () => h.Controller.DecideSave(id, OfficialSaveDecisionKind.SaveProgress, "pause"));
        Assert.True(state.Workspace!.ActionsFor(id).CanObserve);
        Assert.False(state.Workspace.ActionsFor(id).CanAssess);
        state = await StartAsync(h.Controller, () => h.Controller.BeginObservation(id));
        Assert.False(state.Workspace!.ActionsFor(id).CanObserve);
        Assert.True(state.Workspace.ActionsFor(id).CanCapture);
        Assert.True(state.Workspace.ActionsFor(id).CanLoad);
        var restarted = new OfficialUiOperations(h.Careers, h.Entry, h.RunService, h.Finality, h.Content, h.Fixture);
        var reloaded = await restarted.LoadAsync(state.Workspace.SelectedCareerId);
        Assert.False(reloaded.ActionsFor(id).CanLoad);
        var rescanned = await restarted.RefreshSavesAsync(state.Workspace.SelectedCareerId!.Value, Guid.NewGuid());
        Assert.True(rescanned.Workspace.ActionsFor(id).CanLoad);
        await StartAsync(h.Controller, h.Controller.WriteFixtureResult);
        state = await StartAsync(h.Controller, () => h.Controller.CaptureResume(id));
        Assert.True(state.Workspace!.ActionsFor(id).CanAssess);
        Assert.False(state.Workspace.ActionsFor(id).CanLoad);
        Assert.False(state.Workspace.ActionsFor(id).CanCapture);
        state = await StartAsync(h.Controller, () => h.Controller.AssessFinality(id));
        Assert.False(state.Workspace!.ActionsFor(id).CanAssess);
        Assert.False(state.Workspace.ActionsFor(id).CanLoad);
        var record = (await h.Careers.LoadAsync(state.Workspace.SelectedCareerId!.Value))!;
        Assert.Empty(record.Settlements);
        Assert.Empty(record.SafetyLedger);
    }

    [Fact]
    public async Task NativeSavedLoadNeedsFreshSecondConfirmationAndBusyActionsDoNotDispatch()
    {
        var h = await CreateAsync();
        await StartupToCheckpointAsync(h);
        await StartAsync(h.Controller, h.Controller.WriteFixtureSave);
        var state = await StartAsync(h.Controller, h.Controller.RefreshSaves);
        var id = state.Workspace!.Binding!.Sessions.Single().SessionId;
        await StartAsync(h.Controller, () => h.Controller.DecideSave(id, OfficialSaveDecisionKind.SaveProgress, "pause"));
        state = await StartAsync(h.Controller, () => h.Controller.BeginObservation(id));
        var calls = 0;
#pragma warning disable BL0005
        var panel = new LMUPowerPack.App.Components.OfficialInterruptionPanel
        {
            Workspace = state.Workspace, LoadEnabled = true, ConnectionReady = true,
            OnLoad = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<LMUPowerPack.Settlement.Career.OfficialSaveLoadIntent>(new object(),
                (LMUPowerPack.Settlement.Career.OfficialSaveLoadIntent intent) =>
                { Assert.Equal(state.Workspace!.Binding!.AttemptId, intent.AttemptId); Assert.Equal(state.Workspace.Revision, intent.Revision); calls++; }),
            OnCapture = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<SessionId>(new object(), (SessionId _) => calls++)
        };
        panel.AskLoad(id);
        Assert.Equal(0, calls);
        panel.CancelLoad();
        await panel.ConfirmLoad();
        Assert.Equal(0, calls);
        panel.AskLoad(id);
        panel.Busy = true;
        await panel.ConfirmLoad();
        await panel.Capture(id);
        Assert.Equal(0, calls);
        panel.Busy = false;
        panel.AskLoad(id);
        panel.Workspace = state.Workspace! with { Revision = state.Workspace.Revision + 1 };
        await panel.ConfirmLoad();
        Assert.Equal(0, calls);
        panel.Workspace = state.Workspace;
        panel.AskLoad(id);
        await panel.ConfirmLoad();
        Assert.Equal(1, calls);
        await panel.ConfirmLoad();
        Assert.Equal(1, calls);
        panel.LoadEnabled = false;
        panel.AskLoad(id);
        await panel.ConfirmLoad();
        Assert.Equal(1, calls);
        panel.LoadEnabled = true;
        panel.AskLoad(id);
        panel.ConnectionReady = false;
        await panel.ConfirmLoad();
        panel.AskLoad(id);
        await panel.ConfirmLoad();
        Assert.Equal(1, calls);
#pragma warning restore BL0005
    }

    [Fact]
    public async Task NativeInterruptionDnfRequiresConfirmationAndRejectsStaleOrBusyConfirmation()
    {
        var harness = await CreateAsync();
        await StartupToCheckpointAsync(harness);
        var state = await StartAsync(harness.Controller, harness.Controller.RefreshSaves);
        var workspace = state.Workspace!;
        var id = workspace.Binding!.Sessions.Single().SessionId;
        var calls = 0;
#pragma warning disable BL0005 // Exercise component action boundary without a renderer.
        var panel = new LMUPowerPack.App.Components.OfficialInterruptionPanel
        {
            Workspace = workspace,
            OnDnf = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<SessionId>(new object(),
                (SessionId selected) => { Assert.Equal(id, selected); calls++; })
        };
        panel.AskDnf(id);
        Assert.Equal(0, calls);
        Assert.Empty((await harness.Careers.LoadAsync(workspace.SelectedCareerId!.Value))!.Finality!.SaveDecisions);
        panel.CancelDnf();
        await panel.ConfirmDnf();
        Assert.Equal(0, calls);
        panel.AskDnf(id);
        panel.Busy = true;
        await panel.ConfirmDnf();
        Assert.Equal(0, calls);
        panel.Busy = false;
        panel.AskDnf(id);
        panel.Workspace = workspace with { Revision = workspace.Revision + 1 };
        await panel.ConfirmDnf();
        Assert.Equal(0, calls);
        panel.Workspace = workspace;
        panel.AskDnf(id);
        await panel.ConfirmDnf();
        Assert.Equal(1, calls);
        await panel.ConfirmDnf();
        Assert.Equal(1, calls);
#pragma warning restore BL0005
    }

    private sealed class UnavailableBridge : ILmuBridge
    {
        public string SimulatorId => "unavailable";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LmuSimulatorStatus(false, "not configured"));
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request,
            CancellationToken cancellationToken) => throw new InvalidOperationException("not configured");
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
            CancellationToken cancellationToken) => throw new InvalidOperationException("not configured");
    }

    private sealed class BlockingOperations(Task gate) : IOfficialUiOperations
    {
        public int Calls { get; private set; }

        public Task<OfficialOperationResult> ContinueWeekendAsync(CareerId careerId, AttemptId attemptId,
            CancellationToken ct = default) => CreateCareerAsync(ct);

        public async Task<OfficialOperationResult> CreateCareerAsync(CancellationToken ct = default)
        {
            Calls++;
            await gate.WaitAsync(ct);
            return new(Empty, "created");
        }

        private static OfficialWorkspace Empty => new(new UnconfiguredOfficialContentSource().Resolve(),
            [], null, 0, null, false, null, null, [], null, [], [], [], [], []);

        public Task<OfficialWorkspace> LoadAsync(CareerId? selected, CancellationToken ct = default) =>
            Task.FromResult(Empty);
        public Task<OfficialOperationResult> BeginAttemptAsync(CareerId careerId, EventId eventId,
            IReadOnlyList<SessionKind> sessions, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> StartEligibleAsync(CareerId careerId, bool launchIfNotRunning,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> RefreshSavesAsync(CareerId careerId, Guid requestId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> DecideSaveAsync(CareerId careerId, SessionId sessionId,
            OfficialSaveDecisionKind decision, string reason, Guid requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<OfficialOperationResult> BeginObservationAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> CaptureResumeAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> AssessFinalityAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingOperations : IOfficialUiOperations
    {
        public Task<OfficialOperationResult> CreateCareerAsync(CancellationToken ct = default) =>
            throw new OfficialPersistenceException(OfficialPersistenceError.CorruptFile,
                "simulated boundary failure");

        public Task<OfficialWorkspace> LoadAsync(CareerId? selected, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<OfficialOperationResult> BeginAttemptAsync(CareerId careerId, EventId eventId,
            IReadOnlyList<SessionKind> sessions, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> StartEligibleAsync(CareerId careerId, bool launchIfNotRunning,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> RefreshSavesAsync(CareerId careerId, Guid requestId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> DecideSaveAsync(CareerId careerId, SessionId sessionId,
            OfficialSaveDecisionKind decision, string reason, Guid requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<OfficialOperationResult> BeginObservationAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> CaptureResumeAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> AssessFinalityAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FlakyStore(string directory) : OfficialCareerStore(directory)
    {
        public bool Armed { get; set; }

        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (!Armed) return;
            Armed = false;
            throw new IOException("simulated post-commit failure");
        }
    }
}
