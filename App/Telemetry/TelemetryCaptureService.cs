using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LMUPowerPack.Telemetry;

/// <summary>Read-only observer. Never loads a session, drives a car or mutates a career.</summary>
public sealed class TelemetryCaptureService(OfficialCareerStore careers, LmuSettingsStore settings,
    ILmuReadOnlyHttp http, TelemetryRecordingStore store,
    ILogger<TelemetryCaptureService>? logger = null) : IAsyncDisposable
{
    private sealed record Match(DateTime At, long NativeId, OfficialCareerSnapshot Career);

    internal enum IdentityObservationKind { Unknown, Confirmed, Absent, Conflict }

    internal sealed record IdentityObservation(IdentityObservationKind Kind, long NativeId,
        string? CareerId, string? Reason);

    /// <summary>Minimum production continuity state: a resumed segment after an interruption is
    /// still not complete-session evidence even when it produces frames again.</summary>
    internal sealed class RecordingContinuity
    {
        internal const string RecoveryGap =
            "Additional segment after a recording interruption; not complete-session evidence.";
        private bool recorded;

        public void Reset() => recorded = false;

        public string? BeginSegment()
        {
            var gap = recorded ? RecoveryGap : null;
            recorded = true;
            return gap;
        }
    }

    private static readonly TimeSpan SnapshotReuse = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdentityFreshness = TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object lifecycle = new();
    private readonly ILogger<TelemetryCaptureService> _logger = logger ?? NullLogger<TelemetryCaptureService>.Instance;
    private Task? worker, observer;
    private Task? shutdown;
    private bool started;
    private bool disposed;
    private Match? match;
    private IReadOnlyList<OfficialCareerSnapshot>? snapshotCache;
    private long snapshotNativeId;
    private DateTime snapshotReadAt = DateTime.MinValue;
    private long observedNativeId;
    private IdentityObservation observation = new(IdentityObservationKind.Unknown, 0, null, "not observed");
    private TelemetryStatus status = TelemetryStatus.Disconnected;
    public TelemetryStatus Status => Volatile.Read(ref status);
    public event EventHandler? Changed;

    internal IdentityObservation Observation => Volatile.Read(ref observation);
    internal DateTime? ConfirmedAt => Volatile.Read(ref match)?.At;
    internal long? ConfirmedNativeId => Volatile.Read(ref match)?.NativeId;
    internal string? ConfirmedCareerId => Volatile.Read(ref match)?.Career.Career.Id.Value;

    public void Start()
    {
        lock (lifecycle)
        {
            if (disposed) throw new ObjectDisposedException(nameof(TelemetryCaptureService));
            if (started) return;
            started = true;
            observer = Task.Run(() => ObserveIdentityAsync(lifetime.Token));
            worker = Task.Run(() => CaptureAsync(lifetime.Token));
        }
    }

    private async Task ObserveIdentityAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await ObserveIdentityOnceAsync(DateTime.UtcNow, ct).ConfigureAwait(false);
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// One production identity poll. The internal loader parameter is a test seam to count formal
    /// Store reads while exercising the same decisions; production always reads the official Store.
    /// </summary>
    internal async Task ObserveIdentityOnceAsync(DateTime now, CancellationToken ct,
        Func<CancellationToken, Task<IReadOnlyList<OfficialCareerSnapshot>>>? loadSnapshots = null)
    {
        ct.ThrowIfCancellationRequested();
        var load = loadSnapshots ?? (token => careers.LoadAllAsync(token));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var navResponse = await http.GetAsync("/navigation/state", timeout.Token).ConfigureAwait(false);
            if (!navResponse.IsSuccess)
            {
                PublishUnknown("navigation request failed");
                return;
            }
            using var nav = JsonDocument.Parse(navResponse.Body);
            var root = nav.RootElement;
            var loading = false;
            if (root.TryGetProperty("loadingStatus", out var loadingStatus))
            {
                if (loadingStatus.ValueKind != JsonValueKind.Object)
                {
                    PublishUnknown("navigation response has an invalid loadingStatus");
                    return;
                }
                loading = loadingStatus.TryGetProperty("loading", out var flag)
                    && flag.ValueKind == JsonValueKind.True;
            }
            if (loading)
            {
                // Keep loading as an explicit, conservative leave even if the navigation payload is
                // otherwise incomplete.
                MarkAbsent("loading");
                return;
            }
            if (!root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object)
            {
                PublishUnknown("navigation response has no state object");
                return;
            }
            if (!state.TryGetProperty("navigationState", out var navigation)
                || navigation.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(navigation.GetString()))
            {
                // A missing, non-string or empty navigation state cannot prove menu or activity.
                PublishUnknown("navigation response has no usable navigationState");
                return;
            }
            if (navigation.GetString() == "NAV_MAIN_MENU")
            {
                // Menu is an explicit leave; the previous binding is invalid immediately.
                MarkAbsent("main menu");
                return;
            }
            var saveResponse = await http.GetAsync("/rest/sessions/SaveLoad/getSaveJSON", timeout.Token).ConfigureAwait(false);
            if (!saveResponse.IsSuccess)
            {
                PublishUnknown("save session request failed");
                return;
            }
            using var save = JsonDocument.Parse(saveResponse.Body);
            if (!save.RootElement.TryGetProperty("uniqueSessionID", out var idElement))
            {
                PublishUnknown("save session response has no native session");
                return;
            }
            if (!idElement.TryGetInt64(out var native) || native <= 0)
            {
                MarkAbsent("native session ended");
                return;
            }
            if (native != observedNativeId)
            {
                // A changed native session invalidates the old binding immediately and forces a
                // fresh Store read even if the snapshot cache is still inside its reuse window.
                observedNativeId = native;
                InvalidateMatch();
                InvalidateSnapshotCache();
            }
            var needsSnapshot = snapshotCache is null || snapshotNativeId != native
                || now - snapshotReadAt >= SnapshotReuse;
            if (needsSnapshot)
            {
                snapshotCache = await load(timeout.Token).ConfigureAwait(false);
                snapshotNativeId = native;
                // Only a successful Store read moves this timestamp; HTTP success never does.
                snapshotReadAt = now;
            }
            var snapshots = snapshotCache ?? Array.Empty<OfficialCareerSnapshot>();
            var candidates = snapshots.Where(c => !c.SyntheticFixture
                && c.ActiveBinding is { } b && c.ActiveExecution is { } e && b.AttemptId == e.AttemptId
                && (e.ResumeLoad?.NativeSessionId ?? e.NativeSessionId ?? e.Checkpoint?.NativeSessionId) == native).ToArray();
            if (candidates.Length == 1)
            {
                var confirmed = new Match(now, native, candidates[0]);
                Volatile.Write(ref match, confirmed);
                PublishObservation(new(IdentityObservationKind.Confirmed, native,
                    confirmed.Career.Career.Id.Value, null));
                return;
            }
            // A successful Store answer that does not identify exactly one attempt is an explicit
            // absence/conflict. Never keep an older binding through it.
            InvalidateMatch();
            PublishObservation(candidates.Length == 0
                ? new(IdentityObservationKind.Absent, native, null,
                    "no formal attempt matches this native session")
                : new(IdentityObservationKind.Conflict, native, null,
                    $"{candidates.Length} formal attempts match this native session"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            PublishUnknown("identity observation timed out");
        }
        catch (Exception ex) when (ex is IOException or JsonException or HttpRequestException
            or InvalidOperationException or UnauthorizedAccessException or OfficialPersistenceException)
        {
            PublishUnknown(ex.GetBaseException().Message);
        }
    }

    private void MarkAbsent(string reason)
    {
        observedNativeId = 0;
        InvalidateMatch();
        InvalidateSnapshotCache();
        PublishObservation(new(IdentityObservationKind.Absent, 0, null, reason));
    }

    private void InvalidateMatch() => Volatile.Write(ref match, null);

    private void InvalidateSnapshotCache()
    {
        snapshotCache = null;
        snapshotNativeId = 0;
        snapshotReadAt = DateTime.MinValue;
    }

    private void PublishUnknown(string reason)
    {
        var retained = Volatile.Read(ref match);
        PublishObservation(new(IdentityObservationKind.Unknown,
            retained?.NativeId ?? observedNativeId, retained?.Career.Career.Id.Value, reason));
    }

    private void PublishObservation(IdentityObservation next)
    {
        var previous = Volatile.Read(ref observation);
        Volatile.Write(ref observation, next);
        // One log per boundary, not one per 500 ms poll.
        if (previous.Kind == next.Kind && previous.NativeId == next.NativeId
            && string.Equals(previous.CareerId, next.CareerId, StringComparison.Ordinal))
            return;
        switch (next.Kind)
        {
            case IdentityObservationKind.Confirmed:
                _logger.LogInformation("Telemetry identity confirmed: career {CareerId}, native {NativeId}.",
                    next.CareerId, next.NativeId);
                break;
            case IdentityObservationKind.Unknown:
                _logger.LogWarning("Telemetry identity temporarily unconfirmed: {Reason}", next.Reason);
                break;
            case IdentityObservationKind.Absent:
                _logger.LogInformation("Telemetry identity cleared: {Reason}", next.Reason);
                break;
            case IdentityObservationKind.Conflict:
                _logger.LogWarning("Telemetry identity conflict: {Reason}", next.Reason);
                break;
        }
    }

    /// <summary>Freshness comes only from the last confirmed observation; failures never move it.</summary>
    internal static bool IsFreshIdentity(DateTime? confirmedAt, DateTime now, DateTime requireAfter) =>
        confirmedAt is { } at && at >= requireAfter && now - at < IdentityFreshness;

    internal static TelemetryBinding? Bind(OfficialCareerSnapshot career, long native, int session)
    {
        var kind = session is >= 10 and <= 13 ? SessionKind.Race
            : session is >= 5 and <= 8 ? SessionKind.Qualifying : (SessionKind?)null;
        if (kind is null || career.SyntheticFixture || career.ActiveBinding is not { } b || career.ActiveExecution is not { } e
            || e.AttemptId != b.AttemptId || (e.ResumeLoad?.NativeSessionId ?? e.NativeSessionId ?? e.Checkpoint?.NativeSessionId) != native)
            return null;
        var sessions = b.Sessions.Where(s => s.Kind == kind).ToArray();
        if (sessions.Length != 1) return null;
        return new(b.CareerId.Value, b.EventId.Value, b.AttemptId.Value, b.StageId.Value,
            sessions[0].SessionId.Value, kind.Value, e.RunId, native, b.ContentSha256);
    }

    private async Task CaptureAsync(CancellationToken ct)
    {
        using var reader = new LmuTelemetryReader();
        TelemetryRecording? recording = null;
        var connected = false;
        var lastFresh = DateTime.MinValue;
        var lastWritten = DateTime.MinValue;
        var nextSdkCheck = DateTime.MinValue;
        var sdkSupported = false;
        TelemetryFrame? previous = null;
        string? closedSession = null;
        var requireIdentityAfter = DateTime.MinValue;
        var sawStart = false;
        var continuity = new RecordingContinuity();
        var interrupted = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow >= nextSdkCheck)
                    {
                        sdkSupported = LmuTelemetryReader.SupportedSdk(settings.CurrentInstallDirectory);
                        nextSdkCheck = DateTime.UtcNow.AddSeconds(10);
                    }
                    if (!sdkSupported)
                    { Set(new("Unsupported", "POWERPACK · 遥测接口未验证")); await Task.Delay(1000, ct); continue; }
                    if (!connected)
                    {
                        connected = reader.Connect();
                        if (!connected) { Set(TelemetryStatus.Disconnected); await Task.Delay(1000, ct); continue; }
                    }
                    var frame = reader.Read();
                    if (frame is null)
                    {
                        if (DateTime.UtcNow - lastFresh > TimeSpan.FromSeconds(2))
                        {
                            interrupted |= recording is not null;
                            recording?.MarkGap("Shared-memory frames stopped for more than two seconds.");
                            recording?.Close(false, "Telemetry connection interrupted."); recording = null;
                            var gameWindow = previous?.GameWindow ?? FindGameWindow();
                            Set(new(interrupted ? "Interrupted" : "Waiting",
                                interrupted ? "POWERPACK · 记录中断" : "POWERPACK · 已连接，等待比赛", gameWindow));
                            reader.Dispose(); connected = false; previous = null;
                        }
                        await Task.Delay(20, ct); continue;
                    }
                    var boundary = frame.Unloaded || (previous is not null && (frame.NativeSession != previous.NativeSession
                        || frame.Track != previous.Track || frame.StartTime != previous.StartTime || frame.SessionSeconds < previous.SessionSeconds - 1));
                    var startEdge = frame.SessionStarted && previous?.SessionStarted != true;
                    if (boundary || startEdge)
                    {
                        recording?.Close(previous?.SessionEnded == true || previous?.Phase == 8, "Native session boundary."); recording = null;
                        requireIdentityAfter = DateTime.UtcNow; closedSession = null;
                        sawStart = false;
                        continuity.Reset();
                        interrupted = false;
                    }
                    sawStart |= frame.SessionStarted || frame.Phase <= 4;
                    var identity = Volatile.Read(ref match);
                    var binding = identity is { } confirmed
                        && IsFreshIdentity(confirmed.At, DateTime.UtcNow, requireIdentityAfter)
                        ? Bind(confirmed.Career, confirmed.NativeId, frame.NativeSession) : null;
                    // A locked snapshot is coherent, not necessarily new. Do not fabricate samples
                    // from frozen data or count an intentional pause as lost driving evidence.
                    if (binding is not null && !boundary && !startEdge && previous is not null && frame.Phase == previous.Phase
                        && frame.SessionSeconds == previous.SessionSeconds && frame.Player?.ElapsedSeconds == previous.Player?.ElapsedSeconds
                        && !frame.SessionEnded && !frame.Unloaded)
                    {
                        if (recording is not null && frame.InRealtime && frame.Phase != 9
                            && DateTime.UtcNow - lastFresh > TimeSpan.FromSeconds(2))
                        {
                            recording.MarkGap("Driving simulation timestamps stopped advancing.");
                            Set(new("Interrupted", "POWERPACK · 记录中断：驾驶数据未更新", frame.GameWindow));
                        }
                        await Task.Delay(20, ct); continue;
                    }
                    if (recording is not null && DateTime.UtcNow - lastFresh > TimeSpan.FromMilliseconds(500)
                        && frame.Phase != 9 && previous?.Phase != 9
                        && (frame.SessionSeconds > previous!.SessionSeconds || frame.Player?.ElapsedSeconds > previous.Player?.ElapsedSeconds))
                        recording.MarkGap("Sampling gap exceeded 500 ms.");
                    lastFresh = DateTime.UtcNow;
                    previous = frame;
                    if (frame.Unloaded || binding is null)
                    {
                        if (recording is not null)
                        { interrupted = true; recording.MarkGap("Current attempt identity is no longer confirmed."); recording.Close(false, "Binding lost."); recording = null; }
                        Set(new(interrupted ? "Interrupted" : "Waiting", interrupted ? "POWERPACK · 记录中断，未确认本场绑定" : "POWERPACK · 已连接，等待本场绑定", frame.GameWindow));
                        await Task.Delay(40, ct); continue;
                    }
                    var key = $"{binding.RunId}/{binding.NativeSessionId}/{frame.NativeSession}/{frame.Track}/{frame.StartTime}";
                    if (recording is not null && recording.Summary.Binding != binding)
                    { recording.MarkGap("Attempt changed."); recording.Close(false, "Attempt changed."); recording = null; }
                    if (frame.Phase is 7 or 8 || frame.SessionEnded)
                    {
                        if (recording is not null)
                        { recording.Append(frame); recording.Close(frame.SessionEnded || frame.Phase == 8, "Native session ended."); recording = null; }
                        closedSession = key;
                        Set(new("Finished", "POWERPACK · 本场记录已结束", frame.GameWindow));
                    }
                    else if (closedSession != key && frame.Vehicles.Count(v => v.IsPlayer && v.Control != 3) == 1)
                    {
                        if (recording is null)
                        {
                            recording = store.Begin(binding, frame with { SessionStarted = sawStart });
                            if (continuity.BeginSegment() is { } gap) recording.MarkGap(gap);
                        }
                        if (frame.InRealtime && (frame.Player is null || Math.Abs(frame.Player.ElapsedSeconds - frame.SessionSeconds) > 1))
                            recording.MarkGap("Player driving telemetry is missing or stale.");
                        // 20 Hz player data, with the scoring snapshot's own session timestamp.
                        if (DateTime.UtcNow - lastWritten >= TimeSpan.FromMilliseconds(45))
                        { recording.Append(frame); lastWritten = DateTime.UtcNow; }
                        Set(new("Recording", "POWERPACK · 本场比赛记录中", frame.GameWindow, recording.Summary.RecordingId));
                    }
                    else Set(new("Waiting", "POWERPACK · 已连接，等待玩家数据", frame.GameWindow));
                    await Task.Delay(10, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    try { recording?.MarkGap(ex.Message); }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
                    try { recording?.Close(false, ex.Message); }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
                    recording = null; reader.Dispose(); connected = false;
                    interrupted = true;
                    Set(new("Interrupted", "POWERPACK · 记录中断：" + ex.Message, previous?.GameWindow ?? 0));
                    await Task.Delay(1000, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            try { recording?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Set(TelemetryStatus.Disconnected);
        }
    }

    private void Set(TelemetryStatus value)
    {
        if (Status == value) return;
        Volatile.Write(ref status, value); Changed?.Invoke(this, EventArgs.Empty);
    }

    private static nint FindGameWindow()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Le Mans Ultimate"))
        {
            using (process)
            {
                try { if (process.MainWindowHandle != 0) return process.MainWindowHandle; }
                catch (InvalidOperationException) { }
            }
        }
        return 0;
    }

    public ValueTask DisposeAsync()
    {
        Task completion;
        lock (lifecycle)
        {
            if (shutdown is null)
            {
                disposed = true;
                lifetime.Cancel();
                // The shutdown task snapshots the loops under the same lock as Start, so a loop can
                // never be started after cancellation without being awaited.
                shutdown = ShutdownAsync(worker, observer);
            }
            completion = shutdown;
        }
        return new ValueTask(completion);
    }

    private async Task ShutdownAsync(Task? captureLoop, Task? identityLoop)
    {
        try { await AwaitLoopsAsync(captureLoop, identityLoop, _logger).ConfigureAwait(false); }
        finally { lifetime.Dispose(); }
    }

    /// <summary>
    /// Awaits both loops even when one faults, logs every fault and lets the caller release the
    /// lifetime only after both have finished. Cancellation is normal shutdown, not an error.
    /// </summary>
    internal static async Task AwaitLoopsAsync(Task? captureLoop, Task? identityLoop, ILogger? logger)
    {
        var loops = new List<(string Name, Task Task)>(2);
        if (captureLoop is not null) loops.Add(("capture", captureLoop));
        if (identityLoop is not null) loops.Add(("identity", identityLoop));
        if (loops.Count == 0) return;
        try { await Task.WhenAll(loops.Select(loop => loop.Task)).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception) { /* each fault is reported below after both loops have finished */ }
        foreach (var loop in loops)
            if (loop.Task.IsFaulted)
                logger?.LogError(loop.Task.Exception, "Telemetry {Loop} loop stopped with an error.", loop.Name);
    }
}
