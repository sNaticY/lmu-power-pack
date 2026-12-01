using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Persistence;
using LMUPowerPack.Telemetry;
using Microsoft.Extensions.Logging;
using Xunit;
using LogEventId = Microsoft.Extensions.Logging.EventId;

namespace LMUPowerPack.Tests.Telemetry;

public sealed class TelemetryIdentityObservationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "telemetry-identity-tests",
        Guid.NewGuid().ToString("N"));
    private static readonly DateTime Origin = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    private TelemetryCaptureService Service(IdentityHttp http, CapturingLogger? logger = null) => new(
        new OfficialCareerStore(Path.Combine(root, "official")),
        new LmuSettingsStore(Path.Combine(root, "settings")),
        http,
        new TelemetryRecordingStore(Path.Combine(root, "recordings")),
        logger);

    private static Task Observe(TelemetryCaptureService service, DateTime at,
        Func<CancellationToken, Task<IReadOnlyList<OfficialCareerSnapshot>>> load) =>
        service.ObserveIdentityOnceAsync(at, CancellationToken.None, load);

    [Fact]
    public async Task Ten_polls_at_500ms_reuse_the_formal_snapshot_without_extending_the_read_age()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> snapshots = [Snapshot(123)];
        var reads = 0;

        for (var index = 0; index < 10; index++)
            await Observe(service, Origin.AddMilliseconds(index * 500), _ =>
            {
                reads++;
                return Task.FromResult(snapshots);
            });

        // Reads happen at 0 s, 2 s and 4 s, not on every HTTP success.
        Assert.Equal(3, reads);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Confirmed, service.Observation.Kind);
        Assert.Equal(Origin.AddMilliseconds(4500), service.ConfirmedAt);
        Assert.Equal(123, service.ConfirmedNativeId);
    }

    [Fact]
    public async Task Short_failures_keep_the_confirmed_identity_without_extending_its_freshness()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var logger = new CapturingLogger();
        var service = Service(http, logger);
        IReadOnlyList<OfficialCareerSnapshot> snapshots = [Snapshot(123)];

        await Observe(service, Origin, _ => Task.FromResult(snapshots));
        http.FailNav = true;
        await Observe(service, Origin.AddSeconds(1), _ => Task.FromResult(snapshots));
        await Observe(service, Origin.AddSeconds(2), _ => Task.FromResult(snapshots));

        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Unknown, service.Observation.Kind);
        Assert.Equal(Origin, service.ConfirmedAt);
        Assert.True(TelemetryCaptureService.IsFreshIdentity(service.ConfirmedAt, Origin.AddSeconds(2.9), DateTime.MinValue));
        Assert.False(TelemetryCaptureService.IsFreshIdentity(service.ConfirmedAt, Origin.AddSeconds(3), DateTime.MinValue));
        Assert.False(TelemetryCaptureService.IsFreshIdentity(service.ConfirmedAt, Origin.AddSeconds(1), Origin.AddSeconds(2)));
        // The same unknown boundary is logged once, not once per poll.
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Menu_invalidates_the_binding_immediately()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> first = [Snapshot(123)];

        await Observe(service, Origin, _ => Task.FromResult(first));
        http.Menu = true;
        await Observe(service, Origin.AddMilliseconds(500), _ => Task.FromResult(first));

        Assert.Null(service.ConfirmedAt);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Absent, service.Observation.Kind);
    }

    [Theory]
    [InlineData("{\"state\":{}}")]
    [InlineData("{\"state\":{\"navigationState\":\"\"}}")]
    [InlineData("{\"state\":{\"navigationState\":42}}")]
    public async Task Missing_or_invalid_navigation_state_keeps_last_confirmation_without_refresh(string navigationBody)
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> snapshots = [Snapshot(123)];

        await Observe(service, Origin, _ => Task.FromResult(snapshots));
        http.NavigationBody = navigationBody;
        var reads = 0;
        await Observe(service, Origin.AddMilliseconds(500), _ =>
        {
            reads++;
            return Task.FromResult(snapshots);
        });

        Assert.Equal(0, reads);
        Assert.Equal(Origin, service.ConfirmedAt);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Unknown, service.Observation.Kind);
    }

    [Fact]
    public async Task Direct_native_change_forces_a_read_and_the_old_identity_gets_no_grace()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> first = [Snapshot(123)];
        var reads = 0;

        await Observe(service, Origin, _ =>
        {
            reads++;
            return Task.FromResult(first);
        });
        Assert.Equal(1, reads);
        Assert.Equal(123, service.ConfirmedNativeId);

        http.NativeId = 456;
        await Observe(service, Origin.AddMilliseconds(500), _ =>
        {
            reads++;
            throw new IOException("snapshot unavailable");
        });
        // The changed native id forces a read inside the two-second cache window; the failed read
        // cannot keep the previous 123 binding as a grace period.
        Assert.Equal(2, reads);
        Assert.Null(service.ConfirmedAt);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Unknown, service.Observation.Kind);

        IReadOnlyList<OfficialCareerSnapshot> second = [Snapshot(456)];
        await Observe(service, Origin.AddMilliseconds(600), _ =>
        {
            reads++;
            return Task.FromResult(second);
        });
        Assert.Equal(3, reads);
        Assert.Equal(456, service.ConfirmedNativeId);
        Assert.Equal(Origin.AddMilliseconds(600), service.ConfirmedAt);
    }

    [Fact]
    public async Task Multiple_matching_careers_are_a_conservative_conflict_with_no_binding()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> first = [Snapshot(123, "career-a")];

        await Observe(service, Origin, _ => Task.FromResult(first));
        Assert.NotNull(service.ConfirmedAt);

        IReadOnlyList<OfficialCareerSnapshot> conflict = [Snapshot(123, "career-a"), Snapshot(123, "career-b")];
        await Observe(service, Origin.AddSeconds(2.1), _ => Task.FromResult(conflict));

        Assert.Null(service.ConfirmedAt);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Conflict, service.Observation.Kind);
        Assert.Contains("2", service.Observation.Reason);
    }

    [Fact]
    public async Task Snapshot_failure_keeps_the_last_confirmation_only_until_its_original_window_then_retries()
    {
        var http = new IdentityHttp { NativeId = 123 };
        var service = Service(http);
        IReadOnlyList<OfficialCareerSnapshot> snapshots = [Snapshot(123)];
        var reads = 0;

        await Observe(service, Origin, _ =>
        {
            reads++;
            return Task.FromResult(snapshots);
        });
        await Observe(service, Origin.AddSeconds(2), _ =>
        {
            reads++;
            throw new IOException("snapshot unavailable");
        });
        Assert.Equal(2, reads);
        Assert.Equal(Origin, service.ConfirmedAt);
        Assert.Equal(TelemetryCaptureService.IdentityObservationKind.Unknown, service.Observation.Kind);
        Assert.False(TelemetryCaptureService.IsFreshIdentity(service.ConfirmedAt, Origin.AddSeconds(3.1), DateTime.MinValue));

        await Observe(service, Origin.AddSeconds(2.1), _ =>
        {
            reads++;
            return Task.FromResult(snapshots);
        });
        Assert.Equal(3, reads);
        Assert.Equal(Origin.AddSeconds(2.1), service.ConfirmedAt);
    }

    [Fact]
    public void Resumed_recording_segment_still_marks_itself_incomplete()
    {
        var continuity = new TelemetryCaptureService.RecordingContinuity();
        Assert.Null(continuity.BeginSegment());
        Assert.Equal(TelemetryCaptureService.RecordingContinuity.RecoveryGap, continuity.BeginSegment());
        continuity.Reset();
        Assert.Null(continuity.BeginSegment());
    }

    private static OfficialCareerSnapshot Snapshot(long native, string career = "career")
    {
        var careerId = new CareerId(career);
        var attempt = new AttemptId("attempt-" + career);
        var definition = new EventDefinition(new("event"), "Race", EventType.Single, LicenseGrade.R, 0,
            [], OwnershipRequirements.None, [new(new("stage"), "Race", [])], []);
        var binding = new OfficialAttemptBinding(careerId, new("event"), attempt, new("stage"),
            OfficialEntryIntent.LoadWeekend, DateTime.UtcNow,
            FrozenOfficialEvent.Capture(definition, "test"), "hash",
            [new(new("session"), SessionKind.Race)]);
        var setup = new OfficialRunSetup("wec2025", "track", "car", "GT3", ["GT3"], 20, 90, [], 1);
        var execution = new OfficialRunExecution(attempt, "run-" + career, DateTime.UtcNow, setup,
            "setup-hash", false, null, NativeSessionId: native);
        return new OfficialCareerSnapshot
        {
            Career = CareerState.CreateDraft(careerId, LicenseGrade.R),
            Safety = SafetyState.New(),
            ActiveBinding = binding,
            ActiveExecution = execution
        };
    }

    private sealed class IdentityHttp : ILmuReadOnlyHttp
    {
        internal bool Menu, FailNav;
        internal long? NativeId = 123;
        internal string? NavigationBody;

        public Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct)
        {
            if (path == "/navigation/state")
            {
                if (FailNav) return Task.FromResult(new LmuReadOnlyResponse(503, ""));
                if (NavigationBody is { } body) return Task.FromResult(new LmuReadOnlyResponse(200, body));
                var state = Menu ? "NAV_MAIN_MENU" : "NAV_OTHER";
                return Task.FromResult(new LmuReadOnlyResponse(200,
                    $"{{\"state\":{{\"navigationState\":\"{state}\"}},\"loadingStatus\":{{\"loading\":false}}}}"));
            }
            return Task.FromResult(new LmuReadOnlyResponse(200,
                NativeId is { } native ? $"{{\"uniqueSessionID\":{native}}}" : "{}"));
        }

        public Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? jsonBody, CancellationToken ct) =>
            Task.FromResult(new LmuReadOnlyResponse(405, ""));
    }

    private sealed class CapturingLogger : ILogger<TelemetryCaptureService>
    {
        internal List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, LogEventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
