using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Persistence;
using LMUPowerPack.Telemetry;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LMUPowerPack.Tests.Telemetry;

public sealed class TelemetryLifecycleTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "telemetry-lifecycle",
        Guid.NewGuid().ToString("N"));

    private TelemetryCaptureService Capture() => new(
        new OfficialCareerStore(Path.Combine(root, "official")),
        new LmuSettingsStore(Path.Combine(root, "settings")),
        new OfflineHttp(),
        new TelemetryRecordingStore(Path.Combine(root, "recordings")));

    [Fact]
    public async Task Capture_start_is_idempotent_and_dispose_is_repeatable_but_not_restartable()
    {
        var capture = Capture();
        capture.Start();
        capture.Start();
        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => capture.Start());
    }

    [Fact]
    public async Task Capture_dispose_without_start_is_safe_and_single_use()
    {
        var capture = Capture();
        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => capture.Start());
    }

    [Fact]
    public async Task Shutdown_waits_for_both_loops_and_logs_each_failure()
    {
        var releaseIdentity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureLoop = Task.FromException(new InvalidOperationException("capture loop failed"));
        var identityLoop = Task.Run(async () =>
        {
            await releaseIdentity.Task;
            throw new InvalidOperationException("identity loop failed");
        });
        var logger = new CapturingLogger();

        var shutdown = TelemetryCaptureService.AwaitLoopsAsync(captureLoop, identityLoop, logger);
        Assert.False(shutdown.IsCompleted);
        releaseIdentity.SetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(identityLoop.IsCompleted);
        Assert.Contains(logger.Entries, entry => entry.Exception?.GetBaseException().Message == "capture loop failed");
        Assert.Contains(logger.Entries, entry => entry.Exception?.GetBaseException().Message == "identity loop failed");
    }

    [Fact]
    public async Task Hud_starts_and_stops_immediately_and_repeated_close_is_safe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var capture = Capture();
        try
        {
            var hud = new TelemetryHud(capture,
                new HudPreferencesStore(Path.Combine(root, "hud")),
                new UiText(new UiPreferencesStore(Path.Combine(root, "ui"))));
            hud.Start();
            Assert.True(hud.MessageLoopReady);
            hud.Dispose();
            Assert.True(hud.Stopped);
            hud.Dispose();
            Assert.True(hud.Stopped);
            Assert.Null(hud.Error);
        }
        finally { await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
    }

    private sealed class OfflineHttp : ILmuReadOnlyHttp
    {
        public Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct) =>
            Task.FromResult(new LmuReadOnlyResponse(0, "", "offline"));

        public Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? jsonBody, CancellationToken ct) =>
            Task.FromResult(new LmuReadOnlyResponse(0, "", "offline"));
    }

    private sealed class CapturingLogger : ILogger
    {
        internal List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, exception));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
