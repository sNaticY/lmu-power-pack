using LMUPowerPack.App.Ui;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class LmuUiBoundaryTests
{
    [Fact]
    public async Task OperationControllerSurvivesChildNavigationAndBlocksDuplicateStart()
    {
        var operations = new FakeOperations();
        var controller = new LmuUiOperationController(operations);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += (_, _) => { if (!controller.IsBusy) completed.TrySetResult(); };

        Assert.True(controller.Start(EmptyRequest(), launchIfNotRunning: false));
        Assert.True(controller.IsBusy);
        // A panel unmount/remount does not call cancellation; the root-lifetime controller keeps ownership.
        Assert.False(controller.Start(EmptyRequest(), launchIfNotRunning: false));
        Assert.Equal(0, operations.CancelCount);

        operations.Complete();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(controller.IsBusy);
        Assert.Null(controller.Error);
    }

    [Fact]
    public async Task ControllerObservesFailedBackgroundTaskAndReleasesStartGuard()
    {
        var operations = new FakeOperations { StartFailure = new InvalidOperationException("offline test failure") };
        var controller = new LmuUiOperationController(operations);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += (_, _) => { if (!controller.IsBusy) completed.TrySetResult(); };

        Assert.True(controller.Start(EmptyRequest(), launchIfNotRunning: false));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("offline test failure", controller.Error);
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public async Task ShutdownIsRepeatableAndWaitsForTheObservedOperation()
    {
        var operations = new FakeOperations();
        var controller = new LmuUiOperationController(operations);
        Assert.True(controller.Start(EmptyRequest(), launchIfNotRunning: false));
        var first = controller.ShutdownAsync();
        var second = controller.ShutdownAsync();
        Assert.Same(first, second);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, operations.CancelCount);
        Assert.False(controller.IsBusy);
        await controller.DisposeAsync();
        Assert.False(controller.Start(EmptyRequest(), launchIfNotRunning: false));
    }

    [Fact]
    public void SavedIdsRemainUsableBeforeAnyFetchButFreshMissingOrUnownedIdsAreBlocked()
    {
        var empty = Array.Empty<LmuAsset>();
        Assert.True(LmuCatalogSelectionState.CanUse("saved-track", empty, hasSuccessfulCatalog: false));
        Assert.Contains("not checked", LmuCatalogSelectionState.Availability("saved-track", empty, false, "track"));
        Assert.False(LmuCatalogSelectionState.CanPersistChoice("saved-track", empty, catalogFresh: false));

        var current = new[]
        {
            new LmuAsset("owned-track", "Owned", ["Owned"], Owned: true),
            new LmuAsset("locked-track", "Locked", ["Locked"], Owned: false),
        };
        Assert.True(LmuCatalogSelectionState.CanUse("owned-track", current, hasSuccessfulCatalog: true));
        Assert.False(LmuCatalogSelectionState.CanUse("locked-track", current, hasSuccessfulCatalog: true));
        Assert.False(LmuCatalogSelectionState.CanUse("missing-track", current, hasSuccessfulCatalog: true));
        Assert.False(LmuCatalogSelectionState.CanPersistChoice("locked-track", current, catalogFresh: true));
        Assert.Contains("not present", LmuCatalogSelectionState.Availability("missing-track", current, true, "track"));
    }

    [Fact]
    public void FailedRefreshKeepsLastSuccessfulAvailabilityButMakesChoicesStale()
    {
        var lastSuccess = new[] { new LmuAsset("track-1", "Track", ["Track"], Owned: true) };
        // After a failed refresh, UI disables its stale list; persisted selection remains intact.
        Assert.False(LmuCatalogSelectionState.CanPersistChoice("track-1", lastSuccess, catalogFresh: false));
        Assert.True(LmuCatalogSelectionState.CanUse("track-1", lastSuccess, hasSuccessfulCatalog: true));
        Assert.False(LmuCatalogSelectionState.CanUse("track-2", lastSuccess, hasSuccessfulCatalog: true));
    }

    [Fact]
    public void CanceledOrFailedRefreshMarksCatalogStaleWithoutForgettingLastSuccess()
    {
        var fresh = LmuCatalogViewState.Initial.BeginRefresh().Succeed();
        var failed = fresh.BeginRefresh().Fail();
        var canceled = fresh.BeginRefresh().Cancel();

        Assert.False(failed.IsCurrent);
        Assert.True(failed.HasSuccessfulCatalog);
        Assert.True(failed.Failed);
        Assert.False(canceled.IsCurrent);
        Assert.True(canceled.HasSuccessfulCatalog);
        Assert.False(canceled.IsLoading);
    }

    [Fact]
    public void CorruptResultsStorageIsNotPresentedAsAnEmptyRunList()
    {
        Assert.True(LmuResultsPresentation.HasStorageError(null, "Corrupt file. Settings: settings.json · Run: run.json"));
        Assert.False(LmuResultsPresentation.HasStorageError(null, null));
        Assert.False(LmuResultsPresentation.HasStorageError(new LmuRun(), "stale error after successful load"));
    }

    [Theory]
    [InlineData("missing-track", "missing-car")]
    [InlineData("locked-track", "locked-car")]
    public void KnownInvalidSelectionsRemainBlockedAfterViewRemount(string trackId, string carId)
    {
        var session = new LmuCatalogSessionState();
        session.RememberSuccess(
            [new LmuAsset("owned-track", "Owned", ["Owned"], Owned: true),
             new LmuAsset("locked-track", "Locked", ["Locked"], Owned: false)],
            [new LmuAsset("owned-car", "Owned", ["Owned"], Owned: true),
             new LmuAsset("locked-car", "Locked", ["Locked"], Owned: false)]);

        var firstView = session.CreateViewState().BeginRefresh().Succeed();
        Assert.False(LmuCatalogSelectionState.CanUse(trackId, session.Tracks, firstView.HasSuccessfulCatalog));
        Assert.False(LmuCatalogSelectionState.CanUse(carId, session.Cars, firstView.HasSuccessfulCatalog));

        // View disposal drops only its request/freshness state; a new view reads the same session evidence.
        var remountedView = session.CreateViewState();
        Assert.True(remountedView.HasSuccessfulCatalog);
        Assert.False(remountedView.IsCurrent);
        Assert.False(remountedView.IsLoading);
        Assert.False(LmuCatalogSelectionState.CanUse(trackId, session.Tracks, remountedView.HasSuccessfulCatalog));
        Assert.False(LmuCatalogSelectionState.CanUse(carId, session.Cars, remountedView.HasSuccessfulCatalog));
        Assert.False(LmuCatalogSelectionState.CanPersistChoice("owned-track", session.Tracks, remountedView.IsCurrent));
        Assert.True(LmuCatalogSelectionState.CanUse("owned-track", session.Tracks, remountedView.HasSuccessfulCatalog));
    }

    [Fact]
    public void GenuinelyUncheckedSavedIdsRemainEligibleAcrossRemountWithoutRequests()
    {
        var session = new LmuCatalogSessionState();
        foreach (var view in new[] { session.CreateViewState(), session.CreateViewState() })
        {
            Assert.False(view.HasSuccessfulCatalog);
            Assert.False(view.IsCurrent);
            Assert.False(view.IsLoading);
            Assert.Empty(session.Tracks);
            Assert.Empty(session.Cars);
            Assert.True(LmuCatalogSelectionState.CanUse("saved-track", session.Tracks, view.HasSuccessfulCatalog));
            Assert.True(LmuCatalogSelectionState.CanUse("saved-car", session.Cars, view.HasSuccessfulCatalog));
        }
    }

    private static LmuWeekendSetupRequest EmptyRequest() => new(
        "wec2025", "track", "car", "LMGT3", ["GT3"], 20, 95, []);

    private sealed class FakeOperations : ILmuUiOperations
    {
        private readonly TaskCompletionSource<LmuRun> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CancelCount { get; private set; }
        public Exception? StartFailure { get; init; }
        public Task<LmuRun> StartAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning) =>
            StartFailure is null ? _pending.Task : Task.FromException<LmuRun>(StartFailure);
        public Task<LmuRun> ResumeMonitoringAsync() => _pending.Task;
        public Task CancelAsync() { CancelCount++; _pending.TrySetCanceled(); return Task.CompletedTask; }
        public Task AbandonAsync(string reason) => Task.CompletedTask;
        public void Complete() => _pending.TrySetResult(new LmuRun());
    }
}
