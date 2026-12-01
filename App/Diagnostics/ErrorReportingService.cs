using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging;
using Sentry;

namespace LMUPowerPack.App.Diagnostics;

/// <summary>
/// Owns the SDK lifetime. Only explicit, allowlisted error boundaries send. Automatic host,
/// HTTP, diagnostics and metrics integrations are disabled; the host handlers are ours.
/// </summary>
public sealed class ErrorReportingService : IDisposable
{
    public const string ContactEmail = "snatic.liu@gmail.com";
    internal const string Dsn = "https://a4aca3d74ddf2620e54a8386f71e6476@o4512460059705344.ingest.de.sentry.io/4512460122423376";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private readonly UiPreferencesStore preferences;
    private readonly ILogger logger;
    private readonly Func<HttpMessageHandler>? testHandler;
    private readonly bool allowNetwork;
    private readonly object gate = new();
    private readonly SemaphoreSlim consentGate = new(1, 1);
    private readonly ConditionalWeakTable<Exception, object> seen = new();
    private readonly Dictionary<string, (DateTimeOffset Sent, int Suppressed)> duplicates = new();
    private readonly ConcurrentDictionary<SentryId, string> prepared = new();
    private IDisposable? sdk;
    private CancellationTokenSource? sending;
    private int enabled;
    private bool disposed;
    private DateTimeOffset hourStarted = DateTimeOffset.UtcNow;
    private int hourlyCount;

    public string EnvironmentName { get; }
    public string BuildId => ErrorReportPayload.BuildId;
    public string Release => ErrorReportPayload.Release;
    public bool? Consent => preferences.ErrorReporting;
    public bool IsEnabled => Volatile.Read(ref enabled) == 1;
    public string? LastReportId { get; private set; }
    public bool HasLocalFailure { get; private set; }
    public bool NetworkAllowed => allowNetwork;
    internal string CacheDirectory { get; }
    public event Action? Changed;

    internal ErrorReportingService(UiPreferencesStore preferences, ILogger logger, string environment,
        Func<HttpMessageHandler>? testHandler = null, bool allowNetwork = true)
    {
        this.preferences = preferences;
        this.logger = logger;
        this.testHandler = testHandler;
        this.allowNetwork = allowNetwork;
        EnvironmentName = environment is "development" or "test" or "production" ? environment
            : throw new ArgumentException("Unsupported reporting environment.", nameof(environment));
        CacheDirectory = Path.Combine(Path.GetDirectoryName(preferences.FilePath)!, "diagnostics", "error-reports", environment);
        if (preferences.ErrorReporting == true && allowNetwork) Start();
        else TryClearCache();
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
    }

    public async Task SetConsentAsync(bool allow)
    {
        await consentGate.WaitAsync();
        try
        {
            if (disposed) return;
            // Stop and cancel first, including if saving the withdrawal subsequently fails.
            if (!allow) Stop();
            await Task.Run(() =>
            {
                preferences.SaveErrorReporting(allow);
                if (allow && !IsEnabled && allowNetwork)
                {
                    // A new consent never replays reports left over from a withdrawn consent.
                    ClearCache();
                    Start();
                }
                else if (!allow) ClearCache();
            });
        }
        finally { consentGate.Release(); NotifyChanged(); }
    }

    public string? Capture(ErrorReportCode code, Exception exception)
    {
        if (!IsEnabled || exception is OperationCanceledException || !Enum.IsDefined(code)) return null;
        return CaptureCore(code, exception.GetType().FullName ?? "Exception",
            suppressed => ErrorReportPayload.Create(code, exception, EnvironmentName, suppressed), exception);
    }

    public string? CaptureJavaScript(JavaScriptErrorReport? report)
    {
        if (!IsEnabled || report?.IsValid != true) return null;
        var code = report.Kind == "error" ? ErrorReportCode.JavaScriptError : ErrorReportCode.JavaScriptUnhandledRejection;
        return CaptureCore(code, report.ErrorType!,
            suppressed => ErrorReportPayload.Create(report, code, EnvironmentName, suppressed));
    }

    private string? CaptureCore(ErrorReportCode code, string errorType,
        Func<int, (SentryId Id, string Json)> createPayload, Exception? exception = null)
    {
        try
        {
            lock (gate)
            {
                if (sdk is null || !IsEnabled) return null;
                if (exception is not null)
                {
                    if (seen.TryGetValue(exception, out _)) return null;
                    seen.Add(exception, new object());
                }
                var now = DateTimeOffset.UtcNow;
                var key = code + ":" + errorType;
                duplicates.TryGetValue(key, out var previous);
                if (now - previous.Sent < TimeSpan.FromMinutes(5))
                {
                    duplicates[key] = (previous.Sent, previous.Suppressed + 1);
                    return null;
                }
                if (now - hourStarted >= TimeSpan.FromHours(1)) { hourStarted = now; hourlyCount = 0; }
                if (hourlyCount >= 20) return null;
                var payload = createPayload(previous.Suppressed);
                prepared[payload.Id] = payload.Json;
                SentryId result;
                try { result = SentrySdk.CaptureEvent(ErrorReportPayload.Read(payload.Json)); }
                finally { prepared.TryRemove(payload.Id, out _); }
                if (result == SentryId.Empty) return null;
                duplicates[key] = (now, 0);
                hourlyCount++;
                LastReportId = result.ToString();
                logger.LogInformation("Error report {ReportId} queued ({Code}); delivery is not confirmed.", LastReportId, code);
                return LastReportId;
            }
        }
        catch (Exception error) { LocalFailure(error); return null; }
    }

    public string? CaptureTestError()
    {
        if (EnvironmentName == "production") return null;
        try { throw new InvalidOperationException("Explicit PowerPack error-reporting verification."); }
        catch (Exception error) { return Capture(ErrorReportCode.DiagnosticTest, error); }
    }

    private void Start()
    {
        try
        {
            PruneCache();
            var cancellation = new CancellationTokenSource();
            var options = new SentryOptions
            {
                Dsn = Dsn, Environment = EnvironmentName, Release = Release,
                Debug = false, SendDefaultPii = false, IsEnvironmentUser = false,
                AutoSessionTracking = false, TracesSampleRate = 0,
                CaptureFailedRequests = false, SendClientReports = false,
                AttachStacktrace = false, MaxBreadcrumbs = 0, MaxAttachmentSize = 0,
                MaxQueueItems = 100, MaxCacheItems = 100,
                CacheDirectoryPath = CacheDirectory, InitCacheFlushTimeout = TimeSpan.Zero,
                ShutdownTimeout = TimeSpan.Zero,
                RequestBodyCompressionLevel = System.IO.Compression.CompressionLevel.NoCompression,
                CreateHttpMessageHandler = () => new ConsentHandler(this, cancellation.Token,
                    testHandler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false })
            };
            // SDK processors enrich events before this hook. Rebuild from our original serialized
            // allowlist so OS username, device ID, threads, modules, request and scope cannot leak.
            options.SetBeforeSend((report, _) => IsEnabled && prepared.TryGetValue(report.EventId, out var json)
                ? ErrorReportPayload.Read(json) : null);
            options.DisableAppDomainUnhandledExceptionCapture();
            options.DisableUnobservedTaskExceptionCapture();
            options.DisableAppDomainProcessExitFlush();
            options.DisableDiagnosticSourceIntegration();
            options.DisableSystemDiagnosticsMetricsIntegration();
            options.DisableWinUiUnhandledExceptionIntegration();
            options.DisableDuplicateEventDetection(); // This service owns deduplication.
            lock (gate)
            {
                sending = cancellation;
                Volatile.Write(ref enabled, 1);
                try { sdk = SentrySdk.Init(options); }
                catch { Volatile.Write(ref enabled, 0); cancellation.Cancel(); cancellation.Dispose(); sending = null; throw; }
                HasLocalFailure = false;
            }
        }
        catch (Exception error) { LocalFailure(error); }
    }

    private void Stop()
    {
        lock (gate)
        {
            Volatile.Write(ref enabled, 0);
            sending?.Cancel();
            try { sdk?.Dispose(); }
            catch (Exception error) { LocalFailure(error); }
            sdk = null;
            sending?.Dispose();
            sending = null;
            prepared.Clear();
            duplicates.Clear();
        }
    }

    private void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception error) Capture(ErrorReportCode.HostUnhandled, error);
        Flush();
    }
    private void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) =>
        Capture(ErrorReportCode.BackgroundTaskFailed, e.Exception);

    private void Flush()
    {
        try { if (sdk is not null) SentrySdk.FlushAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
        catch (Exception error) { LocalFailure(error); }
    }

    private void PruneCache()
    {
        if (!Directory.Exists(CacheDirectory)) return;
        var files = Directory.EnumerateFiles(CacheDirectory, "*.envelope", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path)).OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
        long bytes = 0;
        for (var index = 0; index < files.Length; index++)
        {
            var file = files[index];
            bytes += file.Length;
            if (index >= 100 || bytes > 10 * 1024 * 1024 || DateTime.UtcNow - file.LastWriteTimeUtc > MaxAge)
                file.Delete();
        }
    }

    private void ClearCache()
    {
        // Delete only SDK envelopes in this dedicated reporting directory, never logs or player files.
        if (Directory.Exists(CacheDirectory))
            foreach (var file in Directory.EnumerateFiles(CacheDirectory, "*.envelope", SearchOption.AllDirectories))
                File.Delete(file);
    }
    private void TryClearCache() { try { ClearCache(); } catch (Exception error) { LocalFailure(error); } }
    private void LocalFailure(Exception error)
    {
        HasLocalFailure = true;
        try { logger.LogWarning(error, "Error reporting failed locally; the application continues."); } catch { }
    }
    private void NotifyChanged() { try { Changed?.Invoke(); } catch { } }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        TaskScheduler.UnobservedTaskException -= OnUnobserved;
        Flush();
        Stop();
    }

    /// <summary>Final send boundary also applies to SDK disk-cache replays.</summary>
    private sealed class ConsentHandler(ErrorReportingService owner, CancellationToken consent,
        HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(consent, token);
            linked.Token.ThrowIfCancellationRequested();
            if (!owner.IsEnabled) throw new OperationCanceledException(consent);
            owner.PruneCache();
            // SDK envelopes contain a header, an item header and a single compact JSON error.
            // Reject other item kinds, oversized reports and stale offline reports before the socket.
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(linked.Token);
            var lines = System.Text.Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var allowed = bytes.Length <= ErrorReportPayload.MaxPayloadBytes + 4096 && lines.Length == 3
                && request.RequestUri?.Host == "o4512460059705344.ingest.de.sentry.io";
            if (allowed)
            {
                using var item = JsonDocument.Parse(lines[1]);
                using var payload = JsonDocument.Parse(lines[2]);
                allowed = item.RootElement.GetProperty("type").GetString() == "event"
                    && payload.RootElement.TryGetProperty("timestamp", out var timestamp)
                    && DateTimeOffset.UtcNow - timestamp.GetDateTimeOffset() <= MaxAge;
            }
            if (!allowed) return new HttpResponseMessage(HttpStatusCode.OK);
            try
            {
                var response = await base.SendAsync(request, linked.Token).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500)
                {
                    response.Dispose();
                    throw new HttpRequestException("Error reporting endpoint is temporarily unavailable.");
                }
                // A wrong/disabled DSN is a local reporting failure too. Do not log response bodies
                // or turn permanent rejections into an endless offline retry queue; SDK owns 429.
                if (!response.IsSuccessStatusCode)
                    owner.LocalFailure(new HttpRequestException($"Error reporting endpoint rejected a report (HTTP {(int)response.StatusCode})."));
                return response;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { owner.LocalFailure(error); throw; }
        }
    }
}
