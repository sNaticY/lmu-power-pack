using LMUPowerPack.App.Ui;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.App.Ui.Official;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Microsoft.Extensions.Logging;
using Xunit;
using EventId = LMUPowerPack.Domain.EventId;

namespace LMUPowerPack.Tests.Diagnostics;

public sealed class ControllerLoggingTests
{
    private static readonly CareerId Career = new("log-career");
    private static readonly AttemptId Attempt = new("log-attempt");

    [Fact]
    public async Task CareerFailureAndDetachedSubscriberAreLoggedWithoutChangingTheOutcome()
    {
        var logger = new RecordingLogger<CareerSessionController>();
        await using var controller = new CareerSessionController(
            (_, _, _) => Task.FromException<CareerOperationResult>(new IOException("store unavailable")),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            logger);
        controller.Changed += (_, _) => throw new InvalidOperationException("detached view");

        Assert.True(controller.StartDispatch(Career));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("store unavailable", controller.State.Error);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error
            && entry.Exception is IOException
            && entry.Message.Contains("dispatch:" + Career.Value, StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task CareerCancellationIsLoggedBelowErrorLevel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger<CareerSessionController>();
        await using var controller = new CareerSessionController(
            async (_, _, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return Result(Guid.Empty);
            },
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            logger);

        Assert.True(controller.StartDispatch(Career));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await controller.PauseObservationAsync(Career).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(controller.State.Error);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task OfficialFailureLogsOperationAndRetryIdentity()
    {
        var requestId = Guid.NewGuid();
        var logger = new RecordingLogger<OfficialSessionController>();
        using var controller = new OfficialSessionController(new ThrowingOfficialOperations(),
            new UnavailableOfficialFixtureActions(), () => requestId, logger);
        controller.Changed += (_, _) => throw new InvalidOperationException("detached view");

        Assert.True(controller.DecideSave(new SessionId("session-1"), OfficialSaveDecisionKind.SaveProgress, "test"));
        await WaitUntilIdleAsync(() => controller.IsBusy);

        Assert.Contains("Select or create a formal career", controller.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error
            && entry.Exception is OfficialPersistenceException
            && entry.Message.Contains("decide", StringComparison.Ordinal)
            && entry.Message.Contains(requestId.ToString(), StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task LmuFailureAndDetachedSubscriberAreLoggedWithoutChangingTheOutcome()
    {
        var logger = new RecordingLogger<LmuUiOperationController>();
        var controller = new LmuUiOperationController(new FailingLmuOperations(), logger);
        controller.Changed += (_, _) => throw new InvalidOperationException("detached view");

        Assert.True(controller.Start(
            new LmuWeekendSetupRequest("wec2025", "track", "car", "LMGT3", ["GT3"], 20, 95, []),
            launchIfNotRunning: false));
        await WaitUntilIdleAsync(() => controller.IsBusy);

        Assert.Contains("offline failure", controller.Error, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error
            && entry.Exception is InvalidOperationException
            && entry.Message.Contains("start run", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException);
    }

    private static CareerOperationResult Result(Guid id,
        CareerOperationStatus status = CareerOperationStatus.Succeeded) =>
        new(status, "exact coordinator reason", id, Career, Attempt, null,
            new(TestContentSource.Instance.Resolve(), [], null, Career, null, [],
                CareerCapabilities.Current, []));

    private static async Task WaitUntilIdleAsync(Func<bool> isBusy)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (isBusy() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.False(isBusy());
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<Entry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add(new(logLevel, formatter(state, exception), exception));
        }

        public sealed record Entry(LogLevel Level, string Message, Exception? Exception);
    }

    private sealed class ThrowingOfficialOperations : IOfficialUiOperations
    {
        public Task<OfficialWorkspace> LoadAsync(CareerId? selected, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<OfficialOperationResult> CreateCareerAsync(CancellationToken ct = default) =>
            throw new OfficialPersistenceException(OfficialPersistenceError.CorruptFile,
                "simulated boundary failure");
        public Task<OfficialOperationResult> BeginAttemptAsync(CareerId careerId, EventId eventId,
            IReadOnlyList<SessionKind> sessions, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> StartEligibleAsync(CareerId careerId, bool launchIfNotRunning,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> RefreshSavesAsync(CareerId careerId, Guid requestId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> DecideSaveAsync(CareerId careerId, SessionId sessionId,
            OfficialSaveDecisionKind decision, string reason, Guid requestId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> BeginObservationAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> CaptureResumeAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OfficialOperationResult> AssessFinalityAsync(CareerId careerId, SessionId sessionId,
            Guid requestId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FailingLmuOperations : ILmuUiOperations
    {
        public Task<LmuRun> StartAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning) =>
            Task.FromException<LmuRun>(new InvalidOperationException("offline failure"));
        public Task<LmuRun> ResumeMonitoringAsync() => Task.FromResult(new LmuRun());
        public Task CancelAsync() => Task.CompletedTask;
        public Task AbandonAsync(string reason) => Task.CompletedTask;
    }
}
