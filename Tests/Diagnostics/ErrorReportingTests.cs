using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using LMUPowerPack.App.Diagnostics;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace LMUPowerPack.Tests.Diagnostics;

public sealed class ErrorReportingTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "error-reporting-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task No_consent_or_corrupt_preferences_never_construct_a_network_client()
    {
        var created = 0;
        using (var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test",
                   () => { created++; return new Recorder(Channel.CreateUnbounded<string>()); }))
        {
            Assert.False(reports.IsEnabled);
            Assert.Null(reports.CaptureTestError());
            await reports.SetConsentAsync(false);
        }
        Assert.False(new UiPreferencesStore(root).ErrorReporting);
        File.WriteAllText(Path.Combine(root, UiPreferencesStore.DefaultFileName), "{broken");
        using var corrupt = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test",
            () => { created++; return new Recorder(Channel.CreateUnbounded<string>()); });
        Assert.False(corrupt.IsEnabled);
        Assert.Null(corrupt.CaptureTestError());
        Assert.Equal(0, created);
        Assert.Equal("{broken", File.ReadAllText(Path.Combine(root, UiPreferencesStore.DefaultFileName)));
    }

    [Fact]
    public async Task Actual_SDK_request_contains_only_allowlisted_error_data_and_deduplicates()
    {
        var preferences = new UiPreferencesStore(root);
        preferences.Save(UiLanguage.Chinese);
        preferences.SaveLmuVr(true);
        var received = Channel.CreateUnbounded<string>();
        using var reports = Create(preferences, received);
        await reports.SetConsentAsync(true);
        preferences.Save(UiLanguage.English);
        var reloaded = new UiPreferencesStore(root);
        Assert.True(reloaded.ErrorReporting);
        Assert.True(reloaded.LmuVr);
        Assert.Equal(UiLanguage.English, reloaded.CurrentLanguage);

        Exception failure;
        try { throw new InvalidOperationException("private-player snatic-secret@example.com C:\\Users\\private-name\\secret-save token=private-token"); }
        catch (Exception error) { failure = error; }
        failure.Data["SteamID"] = "private-steam-id";
        var id = reports.Capture(ErrorReportCode.CareerReadFailed, failure);
        Assert.NotNull(id);
        var wire = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        using var payload = JsonDocument.Parse(wire.Split('\n', StringSplitOptions.RemoveEmptyEntries)[2]);
        var json = payload.RootElement;
        Assert.Equal(id, json.GetProperty("event_id").GetString());
        Assert.Equal("test", json.GetProperty("environment").GetString());
        Assert.Equal(reports.Release, json.GetProperty("release").GetString());
        Assert.Equal("CareerReadFailed", json.GetProperty("tags").GetProperty("error_code").GetString());
        Assert.False(json.TryGetProperty("user", out _));
        Assert.False(json.TryGetProperty("server_name", out _));
        Assert.False(json.TryGetProperty("request", out _));
        Assert.False(json.TryGetProperty("modules", out _));
        Assert.False(json.GetProperty("contexts").TryGetProperty("device", out _));
        Assert.False(json.GetProperty("contexts").TryGetProperty("trace", out _));
        Assert.DoesNotContain("private-", wire);
        Assert.DoesNotContain("C:\\", wire);
        Assert.NotEmpty(json.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames").EnumerateArray());
        Assert.Null(reports.Capture(ErrorReportCode.HostUnhandled, failure));
        Assert.Null(reports.Capture(ErrorReportCode.CareerReadFailed, new InvalidOperationException("another private name")));
        Assert.Null(reports.Capture(ErrorReportCode.CareerReadFailed, new OperationCanceledException()));
        Assert.False(received.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Withdrawal_cancels_inflight_sends_and_clears_only_reporting_envelopes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preferences = new UiPreferencesStore(root);
        using var reports = new ErrorReportingService(preferences, NullLogger.Instance, "test",
            () => new HangingRequest(started, cancelled));
        await reports.SetConsentAsync(true);
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        var localLog = Path.Combine(root, "logs", "keep.log");
        File.WriteAllText(localLog, "local evidence remains");
        Assert.NotNull(reports.CaptureTestError());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await reports.SetConsentAsync(false);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(reports.IsEnabled);
        Assert.False(new UiPreferencesStore(root).ErrorReporting);
        Assert.Null(reports.CaptureTestError());
        Assert.Equal("local evidence remains", File.ReadAllText(localLog));
        Assert.Empty(Directory.EnumerateFiles(reports.CacheDirectory, "*.envelope", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Failed_offline_report_is_replayed_after_restart_without_replaying_before_consent()
    {
        var preferences = new UiPreferencesStore(root);
        var failed = Channel.CreateUnbounded<string>();
        string firstId;
        string cache;
        using (var first = Create(preferences, failed, HttpStatusCode.ServiceUnavailable))
        {
            Assert.Null(first.CaptureTestError());
            await first.SetConsentAsync(true);
            firstId = first.CaptureTestError()!;
            Assert.NotNull(firstId);
            await failed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            cache = first.CacheDirectory;
        }
        Assert.True(Directory.EnumerateFiles(cache, "*.envelope", SearchOption.AllDirectories).Any(),
            "Pending cache files: " + string.Join(", ", Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories)));
        var recovered = Channel.CreateUnbounded<string>();
        using var second = Create(new UiPreferencesStore(root), recovered);
        second.CaptureTestError(); // SDK flushes previous cache when a new event is queued.
        var replay = await recovered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (!replay.Contains(firstId, StringComparison.Ordinal))
            replay = await recovered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(firstId, replay);
    }

    [Fact]
    public async Task JavaScript_reports_validate_locations_and_share_consent_and_rate_limits()
    {
        var received = Channel.CreateUnbounded<string>();
        using var reports = Create(new UiPreferencesStore(root), received);
        var failure = new JavaScriptErrorReport("unhandledrejection", "TypeError",
            [new("map.js", 42, 9)]);
        Assert.Null(reports.CaptureJavaScript(failure));
        await reports.SetConsentAsync(true);
        Assert.Null(reports.CaptureJavaScript(failure with { ErrorType = "private-player" }));
        Assert.Null(reports.CaptureJavaScript(failure with { Frames = [new("C:/Users/private-player/map.js", 42, 9)] }));
        Assert.Null(reports.CaptureJavaScript(failure with { Frames = [new("map.js?token=private-token", 42, 9)] }));
        var id = reports.CaptureJavaScript(failure);
        Assert.NotNull(id);
        var wire = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        using var payload = JsonDocument.Parse(wire.Split('\n', StringSplitOptions.RemoveEmptyEntries)[2]);
        var json = payload.RootElement;
        Assert.Equal("javascript", json.GetProperty("platform").GetString());
        Assert.Equal("JavaScriptUnhandledRejection", json.GetProperty("tags").GetProperty("error_code").GetString());
        var frame = json.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames")[0];
        Assert.Equal("map.js", frame.GetProperty("filename").GetString());
        Assert.Equal(42, frame.GetProperty("lineno").GetInt32());
        Assert.False(frame.TryGetProperty("function", out _));
        Assert.DoesNotContain("private-", wire);
        Assert.Null(reports.CaptureJavaScript(failure));
        await reports.SetConsentAsync(false);
        Assert.Null(reports.CaptureJavaScript(failure with { Kind = "error" }));
    }

    [Theory]
    [InlineData(false, "UiUnhandled")]
    [InlineData(true, "JsInteropFailed")]
    public async Task Component_boundary_renders_fallback_and_reports_once(bool interop, string code)
    {
        var received = Channel.CreateUnbounded<string>();
        using var reports = Create(new UiPreferencesStore(root), received);
        await reports.SetConsentAsync(true);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(reports).AddSingleton<IErrorBoundaryLogger, UnusedBoundaryLogger>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var failure = interop ? (Exception)new JSException("private-js-value") : new InvalidOperationException("private-player");
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ReportingErrorBoundary>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    ["ChildContent"] = (RenderFragment)(builder =>
                    {
                        builder.OpenComponent<FailingComponent>(0);
                        builder.AddAttribute(1, nameof(FailingComponent.Failure), failure);
                        builder.CloseComponent();
                    }),
                    ["ErrorContent"] = (RenderFragment<Exception>)(_ => builder => builder.AddContent(0, "Local error details available"))
                }));
            return rendered.ToHtmlString();
        });
        Assert.Contains("Local error details available", html);
        Assert.DoesNotContain("private-", html);
        var wire = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(code, wire);
        Assert.DoesNotContain("private-", wire);
        Assert.Null(reports.Capture(ErrorReportCode.HostUnhandled, failure));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_switch_explains_when_the_test_host_disables_reporting(bool networkAllowed)
    {
        var preferences = new UiPreferencesStore(root);
        using var reports = new ErrorReportingService(preferences, NullLogger.Instance, "test", allowNetwork: networkAllowed);
        using var services = new ServiceCollection().AddLogging().AddSingleton(reports)
            .AddSingleton(new UiText(preferences)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<LMUPowerPack.App.Components.ErrorReportingSettingsPanel>();
            return rendered.ToHtmlString();
        });
        Assert.Contains("role=\"switch\"", html);
        var switchMarkup = System.Text.RegularExpressions.Regex.Match(html,
            "<input\\b[^>]*\\bid=\"error-reporting-toggle\"[^>]*>").Value;
        Assert.NotEmpty(switchMarkup);
        Assert.Equal(!networkAllowed, switchMarkup.Contains("disabled", StringComparison.Ordinal));
        Assert.Equal(!networkAllowed, html.Contains("offline test window", StringComparison.Ordinal));
    }

    public sealed class FailingComponent : ComponentBase
    {
        [Parameter] public Exception Failure { get; set; } = default!;
        protected override void BuildRenderTree(RenderTreeBuilder builder) => throw Failure;
    }

    private sealed class UnusedBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => throw new InvalidOperationException("The custom boundary owns logging.");
    }

    private static ErrorReportingService Create(UiPreferencesStore preferences, Channel<string> received,
        HttpStatusCode status = HttpStatusCode.OK) => new(preferences, NullLogger.Instance, "test",
        () => new Recorder(received, status));

    private sealed class Recorder(Channel<string> received, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await received.Writer.WriteAsync(await request.Content!.ReadAsStringAsync(token), token);
            return new HttpResponseMessage(status);
        }
    }
    private sealed class HangingRequest(TaskCompletionSource started, TaskCompletionSource cancelled) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { }
    }
}
