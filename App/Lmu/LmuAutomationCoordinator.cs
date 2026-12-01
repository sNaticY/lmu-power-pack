using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Lmu;

/// <summary>Raised when the coordinator refuses or cannot complete a requested operation.</summary>
public class LmuAutomationException : Exception
{
    public LmuAutomationException(string message) : base(message) { }
    public LmuAutomationException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Explicit refusal raised while no run has been adopted or persisted. Callers may safely report
/// this as an effect-free Blocked result; post-adoption failures must use the base exception.
/// </summary>
internal sealed class LmuAutomationPreAdmissionException : LmuAutomationException
{
    public LmuAutomationPreAdmissionException(string message) : base(message) { }
}

/// <summary>A manual check found no published result yet; the weekend remains resumable.</summary>
internal sealed class LmuResultNotReadyException : Exception
{
    public LmuResultNotReadyException() : base("No matching result has been published yet.") { }
}

/// <summary>
/// Serialized coordinator for one explicit LMU automation run: launch (if requested) → proven setup
/// → collect Practice/Qualifying/Race in source order → archive evidence. A run is a CANDIDATE,
/// never a settled result (no SafetyEngine settlement here; a DNF is never treated as final).
/// <para>
/// Singleton lifetime. Ownership is guarded two ways: an in-process <c>SemaphoreSlim</c> serializes
/// callers in this process, and a cross-process <c>lmu-operation.lock</c> lease is held for the
/// WHOLE of Initialize/Start/Resume so two processes cannot both own a run. The observable
/// <see cref="Changed"/> event fires after every durable state transition; <see cref="Current"/> is
/// the latest run (null = idle). Cancel/Abandon do not block — they signal the in-progress
/// operation, which finalizes to Interrupted/Abandoned (cancellation cannot undo completed game
/// mutations). Any failure durably finalizes the run this operation adopted — and only that run.
/// </para>
/// </summary>
public sealed class LmuAutomationCoordinator
{
    private static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OperationLeaseTimeout = TimeSpan.FromSeconds(5);
    private const string OperationLockFileName = "lmu-operation.lock";

    /// <summary>
    /// The six read-backs that gate setup. Each name must be present, and every row with that name
    /// must be Verified; missing, Mismatch and Unverified all fail. The bridge only reports these
    /// facts — this collection is the coordinator's hard decision. Weather/Road/Participants rows
    /// are report-only and never gate.
    /// </summary>
    private static readonly HashSet<string> KeyChecks = new(StringComparer.Ordinal)
    {
        "Season", "Track", "Car", "Length", "Sessions", "AI difficulty",
    };

    private readonly ILmuBridge _bridge;
    private readonly ILmuGameLauncher _launcher;
    private readonly LmuSettingsStore _settingsStore;
    private readonly LmuRunStore _runStore;
    private readonly LmuEvidenceStore _evidenceStore;
    private readonly TimeSpan _startupTimeout;
    private readonly string _operationLockPath;
    private readonly TimeSpan _operationLeaseTimeout;
    private readonly Func<CancellationToken, Task<string?>>? _operationGuard;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Synchronizes publication, cancellation, and disposal of the in-progress token source so
    // Cancel/Abandon can never race the operation's teardown (which would otherwise call Cancel on
    // a disposed source).
    private readonly object _ctsSync = new();
    private CancellationTokenSource? _cts;
    private volatile string? _abandonReason;
    private volatile LmuRun? _current;
    // Only installed while holding _gate + the operation lease. Never use Changed for durable
    // formal checkpoints: UI subscribers are synchronous notifications, not a transaction boundary.
    private Func<LmuRun, CancellationToken, Task>? _checkpointObserver;

    public LmuAutomationCoordinator(
        ILmuBridge bridge,
        ILmuGameLauncher launcher,
        LmuSettingsStore settingsStore,
        LmuRunStore runStore,
        LmuEvidenceStore evidenceStore,
        TimeSpan? startupTimeout = null)
        : this(bridge, launcher, settingsStore, runStore, evidenceStore, startupTimeout,
            operationLockPath: null, operationGuard: null, operationLeaseTimeout: null)
    {
    }

    /// <summary>
    /// Composition seam for one-shot Practice that must share the same cross-process
    /// operation lease and for a read-only exclusion guard evaluated UNDER that lease, before any
    /// run is adopted. The guard returns a non-null reason to refuse the operation. Internal so
    /// production UI cannot bypass the central capability/domain wiring.
    /// </summary>
    internal LmuAutomationCoordinator(
        ILmuBridge bridge,
        ILmuGameLauncher launcher,
        LmuSettingsStore settingsStore,
        LmuRunStore runStore,
        LmuEvidenceStore evidenceStore,
        TimeSpan? startupTimeout,
        string? operationLockPath,
        Func<CancellationToken, Task<string?>>? operationGuard,
        TimeSpan? operationLeaseTimeout,
        bool manualResultChecks = false)
    {
        _bridge = bridge;
        _launcher = launcher;
        _settingsStore = settingsStore;
        _runStore = runStore;
        _evidenceStore = evidenceStore;
        _startupTimeout = startupTimeout ?? DefaultStartupTimeout;
        _operationLockPath = string.IsNullOrWhiteSpace(operationLockPath)
            ? Path.Combine(runStore.DirectoryPath, OperationLockFileName)
            : Path.GetFullPath(operationLockPath);
        _operationGuard = operationGuard;
        _operationLeaseTimeout = operationLeaseTimeout ?? OperationLeaseTimeout;
        ManualResultChecks = manualResultChecks;
    }

    /// <summary>Fires after every durable run state transition, carrying the new run.</summary>
    public event EventHandler<LmuRun>? Changed;

    /// <summary>The latest run, or null when idle. Use <see cref="Changed"/> for progress.</summary>
    public LmuRun? Current => _current;

    public bool ManualResultChecks { get; }

    public async Task<LmuGridPreview> PreviewGridAsync(LmuWeekendSetupRequest request, CancellationToken ct)
    {
        static LmuGridPreview Busy() => new(null, new Dictionary<string, int>(), "LMU is busy; opponent count is unconfirmed.");
        if (_bridge is not LmuSimulatorBridge bridge || !await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return Busy();
        try
        {
            using var lease = await TryAcquireOperationLeaseAsync(ct, TimeSpan.Zero).ConfigureAwait(false);
            if (lease is null) return Busy();
            await EnsureOperationGuardAsync(ct, loading: true).ConfigureAwait(false);
            return await bridge.PreviewGridAsync(request, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Serialize an existing-save load without adopting/replacing a run or starting
    /// monitoring. The caller validates the exact formal identity under this same lease.</summary>
    internal async Task<T> WithOperationLeaseAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new LmuAutomationPreAdmissionException("An LMU operation is already running.");
        try
        {
            using var lease = await AcquireOperationLeaseAsync(ct).ConfigureAwait(false);
            await EnsureOperationGuardAsync(ct).ConfigureAwait(false);
            return await operation(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Loads settings and the persisted run. An active run left behind by a prior process is marked
    /// <see cref="LmuRunStatus.Interrupted"/> (duplicate-active detection across restart); it can
    /// then be resumed (watch only) or abandoned. No launch or setup is performed here.
    /// <para>
    /// Ownership is inferred, not assumed: the run is only marked Interrupted when the exclusive
    /// cross-process operation lease is free, which proves no other process is mid-operation. If
    /// another process holds the lease this returns without touching that process's live run.
    /// </para>
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await TryAcquireOperationLeaseAsync(ct, TimeSpan.Zero).ConfigureAwait(false);
            if (lease is null)
                return; // another process owns an in-flight operation

            var run = await _runStore.LoadAsync(ct).ConfigureAwait(false);
            if (run is not null && run.IsActive)
            {
                run = run with
                {
                    Status = LmuRunStatus.Interrupted,
                    Detail = "An active run was interrupted (the app restarted mid-run).",
                };
                await PersistAsync(run, ct).ConfigureAwait(false);
            }
            else
            {
                _current = run;
                if (run is not null)
                    NotifyChanged(run);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts a run: validates the whole request, persists RunId + frozen install/results root
    /// before any mutation, launches if requested and not running, runs proven setup (fail-closed on
    /// !Ok / key mismatch / key unverified / missing key), then collects and archives each session.
    /// Returns the terminal run. Rejects any unresolved run (active or interrupted).
    /// </summary>
    public Task<LmuRun> StartAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning, CancellationToken ct = default) =>
        StartCoreAsync(request, launchIfNotRunning, null, null, ct);

    internal Task<LmuRun> StartBoundAsync(string runId, LmuWeekendSetupRequest request, bool launchIfNotRunning,
        Func<LmuRun, CancellationToken, Task> checkpointObserver, CancellationToken ct) =>
        StartCoreAsync(request, launchIfNotRunning, runId, checkpointObserver, ct);

    internal async Task<string?> PrepareSeasonAsync(string season, CancellationToken ct)
    {
        // Non-live fixture bridges do not manipulate the game's global season.
        if (_bridge is not LmuSimulatorBridge bridge) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireOperationLeaseAsync(ct).ConfigureAwait(false);
            await EnsureOperationGuardAsync(ct, loading: true).ConfigureAwait(false);
            return await bridge.PrepareSeasonAsync(season, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Only for callers already inside WithOperationLeaseAsync. Never acquire a nested
    /// lease; the native bridge still requires an idle menu and verifies the selected season.</summary>
    internal Task<string?> PrepareSeasonUnderLeaseAsync(string season, CancellationToken ct)
    {
        EnsureLoadingCompatible();
        return _bridge is LmuSimulatorBridge bridge ? bridge.PrepareSeasonAsync(season, ct) : Task.FromResult<string?>(null);
    }

    /// <summary>One-shot Practice: shared live-operation lease, but no run/evidence persistence,
    /// launch, restart recovery or formal checkpoint. Cancellation cannot undo LMU mutations.</summary>
    internal Task<LmuRun> StartPracticeAsync(LmuWeekendSetupRequest request,
        Func<CancellationToken, Task<string?>> admissionGuard, CancellationToken ct) =>
        StartStandaloneAsync(request, SessionKind.Practice, admissionGuard, ct);

    internal async Task<LmuRun> StartStandaloneAsync(LmuWeekendSetupRequest request, SessionKind kind,
        Func<CancellationToken, Task<string?>> admissionGuard, CancellationToken ct)
    {
        var errors = LmuSimulatorBridge.Validate(request);
        if (kind is not (SessionKind.Practice or SessionKind.Qualifying)
            || errors.Count > 0 || request.Sessions.Count != 1 || request.Sessions[0].Kind != kind)
            throw new LmuAutomationPreAdmissionException("A valid standalone session request is required.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireOperationLeaseAsync(ct).ConfigureAwait(false);
            await EnsureOperationGuardAsync(ct, loading: true).ConfigureAwait(false);
            var block = await admissionGuard(ct).ConfigureAwait(false);
            if (block is not null) throw new LmuAutomationPreAdmissionException(block);
            var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
            var install = ResolveInstallDirectory(settings.InstallDirectory);
            if (_launcher.ResolveExecutablePath(install) is null)
                throw new LmuAutomationPreAdmissionException("No recognized LMU executable in the configured directory.");

            var now = DateTime.UtcNow;
            var run = new LmuRun
            {
                RunId = Guid.NewGuid().ToString("N"), Status = LmuRunStatus.SettingUp,
                CreatedAtUtc = now, NotBeforeUtc = now, Request = Snapshot(request),
                InstallDirectory = install, ResultsRoot = LmuResultWatcher.ResultsDirectoryFor(install)
            };
            void Publish(LmuRun value) { _current = value; Changed?.Invoke(this, value); }
            Publish(run);
            try
            {
                var report = await _bridge.SetUpWeekendAsync(request, ct).ConfigureAwait(false);
                var failure = EvaluateSetup(report);
                if (failure is not null) throw new LmuAutomationException(failure);
                var names = (report.ResolvedTrackNames ?? []).ToList();
                if (names.Count == 0) throw new LmuAutomationException("Setup resolved no track names.");
                run = run with { Status = LmuRunStatus.AwaitingResult, ExpectedTrackNames = names,
                    NativeSessionId = report.NativeSessionId, NativeLoadWindow = report.NativeLoadWindow };
                Publish(run);
                if (ManualResultChecks) return run;
                var session = request.Sessions[0];
                var collected = await _bridge.AwaitSessionResultAsync(new LmuSessionExpectation(
                    kind, request.TrackAssetId, request.CarAssetId, session.Length,
                    ToLocalFloor(now), names, run.ResultsRoot, run.NativeSessionId,
                    NativeLoadWindow: run.NativeLoadWindow), ct).ConfigureAwait(false);
                run = UpsertSession(run, new LmuRunSession
                {
                    Kind = kind, Status = LmuRunSessionStatus.Collected,
                    Result = collected.Result, PostChecks = collected.PostChecks.ToList(), StandaloneEvidence = collected.Evidence
                }) with { Status = LmuRunStatus.EvidenceCaptured, Detail = "Practice finished; nothing archived or settled." };
            }
            catch (OperationCanceledException)
            {
                run = run with { Status = LmuRunStatus.Failed, Detail = "Practice cancelled; no progress saved. LMU may still be running." };
            }
            catch (Exception exception)
            {
                run = run with { Status = LmuRunStatus.Failed, Detail = exception.Message };
            }
            Publish(run);
            return run;
        }
        finally { _gate.Release(); }
    }

    private async Task<LmuRun> StartCoreAsync(LmuWeekendSetupRequest request, bool launchIfNotRunning,
        string? boundRunId, Func<LmuRun, CancellationToken, Task>? checkpointObserver, CancellationToken ct)
    {
        // Full, pure request validation (reusing the bridge's validator) BEFORE any persistence,
        // probe, or launch — not just the identity fields.
        var validationErrors = LmuSimulatorBridge.Validate(request);
        if (validationErrors.Count > 0)
            throw new LmuAutomationPreAdmissionException($"Request is invalid: {string.Join(" ", validationErrors)}");

        // Fast reject without blocking on the gate: any unresolved run reserves the slot.
        var preExisting = await _runStore.LoadAsync(ct).ConfigureAwait(false);
        if (preExisting is not null && preExisting.IsUnresolved)
            throw new LmuAutomationPreAdmissionException(
                $"A run '{preExisting.RunId}' already exists and is unresolved; resume or abandon it first.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_ctsSync) { _cts = cts; }
        try
        {
            // Cross-process exclusive lease, held for the WHOLE operation. Acquired outside the
            // failure-handling block so a failure to acquire must not finalize (it may be another
            // process's live run).
            using var lease = await AcquireOperationLeaseAsync(cts.Token).ConfigureAwait(false);
            _checkpointObserver = checkpointObserver;

            // Pre-admission refusals happen while the shared lease is held but before a run is
            // adopted, so they propagate directly instead of entering failure cleanup.
            await EnsureOperationGuardAsync(cts.Token, loading: true).ConfigureAwait(false);

            string? adoptedRunId = null;
            try
            {
                var existing = await _runStore.LoadAsync(cts.Token).ConfigureAwait(false);
                if (existing is not null && existing.IsUnresolved)
                    throw new LmuAutomationPreAdmissionException(
                        $"A run '{existing.RunId}' already exists and is unresolved; resume or abandon it first.");

                var settings = await _settingsStore.LoadAsync(cts.Token).ConfigureAwait(false);

                // Normalize to an absolute path BEFORE deriving/freezing the results root; a
                // relative install string is not identity. Reject an install that lacks a
                // recognized executable.
                var installDirectory = ResolveInstallDirectory(settings.InstallDirectory);
                if (_launcher.ResolveExecutablePath(installDirectory) is null)
                    throw new LmuAutomationException(
                        $"No recognized LMU executable in '{installDirectory}'; refusing to start.");
                var resultsRoot = LmuResultWatcher.ResultsDirectoryFor(installDirectory);

                var nowUtc = DateTime.UtcNow;
                var run = new LmuRun
                {
                    RunId = boundRunId ?? Guid.NewGuid().ToString("N"),
                    Status = LmuRunStatus.Created,
                    CreatedAtUtc = nowUtc,
                    NotBeforeUtc = nowUtc,
                    Request = Snapshot(request),
                    InstallDirectory = installDirectory,
                    ResultsRoot = resultsRoot,
                };
                await PersistAsync(run, cts.Token).ConfigureAwait(false);
                adoptedRunId = run.RunId;

                if (launchIfNotRunning)
                {
                    var running = (await _bridge.ProbeAsync(cts.Token).ConfigureAwait(false)).Running;
                    if (!running)
                    {
                        await PersistAsync(run with { Status = LmuRunStatus.Launching }, cts.Token).ConfigureAwait(false);
                        await _launcher.LaunchAsync(installDirectory, cts.Token).ConfigureAwait(false);
                        if (!await WaitForReadyAsync(_startupTimeout, cts.Token).ConfigureAwait(false))
                        {
                            return await FinalizeAsync(run, LmuRunStatus.Failed,
                                "The game did not become ready within the startup timeout.", cts.Token).ConfigureAwait(false);
                        }
                    }
                }

                await PersistAsync(run with { Status = LmuRunStatus.SettingUp }, cts.Token).ConfigureAwait(false);
                var report = await _bridge.SetUpWeekendAsync(request, cts.Token, async (nativeId, token) =>
                {
                    run = run with { Status = LmuRunStatus.SettingUp, NativeSessionId = nativeId };
                    await PersistAsync(run, token).ConfigureAwait(false);
                }).ConfigureAwait(false);

                var failure = EvaluateSetup(report);
                if (failure is not null)
                    return await FinalizeAsync(run, LmuRunStatus.Failed, failure, cts.Token).ConfigureAwait(false);

                var expected = (report.ResolvedTrackNames ?? []).ToList();
                if (expected.Count == 0)
                {
                    return await FinalizeAsync(run, LmuRunStatus.Failed,
                        "Setup resolved no track names; refusing to collect against a wildcard match.", cts.Token).ConfigureAwait(false);
                }

                run = run with { ExpectedTrackNames = expected, NativeSessionId = report.NativeSessionId,
                    NativeLoadWindow = report.NativeLoadWindow };
                await PersistAsync(run with { Status = LmuRunStatus.AwaitingResult }, cts.Token).ConfigureAwait(false);

                if (ManualResultChecks) return _current!;
                return await CollectAsync(run, cts.Token).ConfigureAwait(false);
            }
            catch (LmuAutomationPreAdmissionException) when (adoptedRunId is null)
            {
                throw; // explicit pre-mutation refusal must not enter failure cleanup
            }
            catch (OperationCanceledException)
            {
                return await OnCancelledAsync(ct, adoptedRunId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await OnFailedAsync(ex, adoptedRunId).ConfigureAwait(false);
            }
        }
        finally
        {
            _checkpointObserver = null;
            lock (_ctsSync) { _cts = null; }
            _abandonReason = null;
            cts.Dispose();
            _gate.Release();
        }
    }

    /// <summary>
    /// Resumes watching for results from an <see cref="LmuRunStatus.Interrupted"/> or
    /// <see cref="LmuRunStatus.AwaitingResult"/> run using the persisted identity (track names, car,
    /// session, not-before) and the frozen results root. It NEVER calls setup or loadGame. Skips
    /// already-collected sessions only after their archived evidence is re-verified (hash + length)
    /// independently of the original game file.
    /// </summary>
    public Task<LmuRun> ResumeMonitoringAsync(CancellationToken ct = default) => ResumeCoreAsync(null, null, ct);

    internal Task<LmuRun> ResumeBoundMonitoringAsync(string expectedRunId,
        Func<LmuRun, CancellationToken, Task> checkpointObserver, CancellationToken ct,
        LmuNativeLoadWindow? raceAfterResumedQualifying = null) =>
        ResumeCoreAsync(expectedRunId, checkpointObserver, ct, raceAfterResumedQualifying);

    private async Task<LmuRun> ResumeCoreAsync(string? expectedRunId,
        Func<LmuRun, CancellationToken, Task>? checkpointObserver, CancellationToken ct,
        LmuNativeLoadWindow? raceAfterResumedQualifying = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_ctsSync) { _cts = cts; }
        try
        {
            using var lease = await AcquireOperationLeaseAsync(cts.Token).ConfigureAwait(false);

            string? adoptedRunId = null;
            try
            {
                // Same lease and guard as Start: a resume cannot adopt another domain's run.
                await EnsureOperationGuardAsync(cts.Token).ConfigureAwait(false);

                var run = await _runStore.LoadAsync(cts.Token).ConfigureAwait(false)
                    ?? throw new LmuAutomationException("No run to resume.");

                // This check is UNDER the operation lease, before adoption/failure cleanup. A
                // replaced latest run must neither be monitored nor finalized by an old career.
                if (expectedRunId is not null && run.RunId != expectedRunId)
                    throw new LmuAutomationException("The latest run is not the career's bound run; monitoring was not resumed.");

                if (run.Status is not (LmuRunStatus.AwaitingResult or LmuRunStatus.Interrupted))
                    throw new LmuAutomationException($"Cannot resume a run in state '{run.Status}'.");

                if (checkpointObserver is not null)
                    await checkpointObserver(run, cts.Token).ConfigureAwait(false);
                _checkpointObserver = checkpointObserver;

                adoptedRunId = run.RunId;

                if (run.ExpectedTrackNames.Count == 0)
                {
                    return await FinalizeAsync(run, LmuRunStatus.Failed,
                        "No expected track names persisted; refusing to resume against a wildcard match.", cts.Token).ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(run.ResultsRoot))
                    throw new LmuAutomationException(
                        "The run has no frozen results root; refusing to resume against mutable settings.");

                await PersistAsync(run with { Status = LmuRunStatus.AwaitingResult }, cts.Token).ConfigureAwait(false);
                return await CollectAsync(run, cts.Token, raceAfterResumedQualifying).ConfigureAwait(false);
            }
            catch (LmuAutomationPreAdmissionException) when (adoptedRunId is null)
            {
                throw; // explicit pre-mutation refusal must not enter failure cleanup
            }
            catch (OperationCanceledException)
            {
                return await OnCancelledAsync(ct, adoptedRunId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ManualResultChecks && adoptedRunId is not null)
                    return await FinalizeLatestAsync(LmuRunStatus.Interrupted,
                        "Result check could not finish. The weekend is retained; retry checking. " + ex.Message,
                        adoptedRunId).ConfigureAwait(false);
                return await OnFailedAsync(ex, adoptedRunId).ConfigureAwait(false);
            }
        }
        finally
        {
            _checkpointObserver = null;
            lock (_ctsSync) { _cts = null; }
            _abandonReason = null;
            cts.Dispose();
            _gate.Release();
        }
    }

    /// <summary>Signals the in-progress operation to stop; it finalizes the run as Interrupted.</summary>
    public Task CancelAsync(CancellationToken ct = default)
    {
        lock (_ctsSync) { _cts?.Cancel(); }
        return Task.CompletedTask;
    }

    internal async Task StopMonitoringForAttemptCloseAsync(string runId, CancellationToken ct)
    {
        if (_current?.RunId == runId) await CancelAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _gate.Release();
    }

    // Called only while the caller owns the operation lease and has discarded the formal binding.
    internal async Task DiscardFailedRunAsync(string runId, CancellationToken ct)
    {
        await _runStore.DiscardFailedRunAsync(runId, ct).ConfigureAwait(false);
        if (_current?.RunId == runId) _current = await _runStore.LoadAsync(ct).ConfigureAwait(false);
    }

    internal async Task RefreshCurrentUnderLeaseAsync(CancellationToken ct) =>
        _current = await _runStore.LoadAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Signals the in-progress operation to stop and finalize as Abandoned; if no operation is
    /// running, marks the persisted unresolved run (including an Interrupted one) Abandoned
    /// directly — provided the cross-process lease is free.
    /// </summary>
    public async Task AbandonAsync(string reason, CancellationToken ct = default)
    {
        _abandonReason = string.IsNullOrWhiteSpace(reason) ? "Abandoned by user." : reason.Trim();
        lock (_ctsSync) { _cts?.Cancel(); }

        // Idle path: only mark directly when no in-process operation is running and we can own the
        // cross-process lease. If the in-process operation is still unwinding it holds both the gate
        // and the lease and will finalize with _abandonReason above.
        if (await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            try
            {
                using var lease = await TryAcquireOperationLeaseAsync(ct, TimeSpan.Zero).ConfigureAwait(false);
                if (lease is null)
                    return;

                var run = await _runStore.LoadAsync(ct).ConfigureAwait(false);
                if (run is not null && run.IsUnresolved)
                {
                    await PersistAsync(run with { Status = LmuRunStatus.Abandoned, Detail = _abandonReason }, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _abandonReason = null;
                _gate.Release();
            }
        }
    }

    /// <summary>Checks the current memory-only Practice/placement once; never loads or persists it.</summary>
    internal async Task<LmuRun> CheckStandaloneResultAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireOperationLeaseAsync(ct).ConfigureAwait(false);
            await EnsureOperationGuardAsync(ct).ConfigureAwait(false);
            var run = _current ?? throw new LmuAutomationException("No standalone session to check.");
            if (run.Status != LmuRunStatus.AwaitingResult) return run;
            var session = run.Request.Sessions.Single();
            try
            {
                var collected = await _bridge.AwaitSessionResultAsync(new(
                    session.Kind, run.Request.TrackAssetId, run.Request.CarAssetId, session.Length,
                    ToLocalFloor(run.NotBeforeUtc), run.ExpectedTrackNames, run.ResultsRoot, run.NativeSessionId,
                    NativeLoadWindow: run.NativeLoadWindow, CheckOnce: true), ct).ConfigureAwait(false);
                run = UpsertSession(run, new LmuRunSession
                {
                    Kind = session.Kind, Status = LmuRunSessionStatus.Collected,
                    Result = collected.Result, PostChecks = collected.PostChecks.ToList(), StandaloneEvidence = collected.Evidence
                }) with { Status = LmuRunStatus.EvidenceCaptured, Detail = "Practice finished; nothing archived or settled." };
            }
            catch (LmuResultNotReadyException)
            { run = run with { Detail = "No matching result yet. Finish or exit the session in LMU, then check again." }; }
            _current = run;
            NotifyChanged(run);
            return run;
        }
        finally { _gate.Release(); }
    }

    // ---- internals ---------------------------------------------------------

    private async Task<LmuRun> CollectAsync(LmuRun run, CancellationToken ct,
        LmuNativeLoadWindow? raceAfterResumedQualifying = null)
    {
        foreach (var sessionRequest in run.Request.Sessions)
        {
            var collectedSession = run.Sessions.FirstOrDefault(
                s => s.Kind == sessionRequest.Kind && s.Status == LmuRunSessionStatus.Collected);

            if (collectedSession is not null)
            {
                // Skip an already-collected session ONLY after re-verifying its archived evidence
                // (hash + length) on disk, independently of the original game file.
                if (collectedSession.Evidence is not { } archived)
                    return await FinalizeAsync(run, LmuRunStatus.Failed,
                        "A collected session is missing its archived evidence.", ct).ConfigureAwait(false);

                try
                {
                    await _evidenceStore.VerifyAsync(archived, ct).ConfigureAwait(false);
                }
                catch (LmuPersistenceException ex)
                {
                    return await FinalizeAsync(run, LmuRunStatus.Failed,
                        $"Archived evidence verification failed: {ex.Message}", ct).ConfigureAwait(false);
                }

                continue;
            }

            var continuationWindow = sessionRequest.Kind == SessionKind.Race ? raceAfterResumedQualifying : null;
            var knownHeaders = run.Sessions.Where(s => s.Evidence?.NativeSessionId == run.NativeSessionId)
                .Select(s => s.Evidence!.NativeLoadTimestamp).OfType<DateTime>()
                .Where(timestamp => continuationWindow is null || continuationWindow.Contains(timestamp)).Distinct().ToArray();
            var expectation = new LmuSessionExpectation(
                sessionRequest.Kind,
                run.Request.TrackAssetId,
                run.Request.CarAssetId,
                sessionRequest.Length,
                ToLocalFloor(continuationWindow?.StartedAtUtc.AddSeconds(-1) ?? run.NotBeforeUtc),
                run.ExpectedTrackNames,
                run.ResultsRoot,
                run.NativeSessionId,
                knownHeaders,
                continuationWindow ?? run.NativeLoadWindow, CheckOnce: ManualResultChecks);

            LmuCollectedSession collected;
            try { collected = await _bridge.AwaitSessionResultAsync(expectation, ct).ConfigureAwait(false); }
            catch (LmuResultNotReadyException) when (ManualResultChecks)
            {
                run = run with { Status = LmuRunStatus.AwaitingResult,
                    Detail = "Results are not complete yet. Collected sessions and saves are retained. Continue the weekend in LMU or check again later." };
                await PersistAsync(run, ct).ConfigureAwait(false);
                return run;
            }

            if (run.NativeSessionId is { } nativeId && collected.Evidence.NativeSessionId != nativeId)
                return await FinalizeAsync(run, LmuRunStatus.Failed,
                    "Collected result belongs to a different or unverified native weekend.", ct).ConfigureAwait(false);

            // Fail closed: if the exact bytes cannot be re-hashed/re-parsed/archived, do not record
            // a candidate whose evidence cannot be reproduced.
            LmuArchivedEvidence archivedEvidence;
            try
            {
                archivedEvidence = await _evidenceStore.ArchiveAsync(run.RunId, collected.Evidence, ct).ConfigureAwait(false);
                if (run.NativeSessionId is { } linkedNative)
                    archivedEvidence = archivedEvidence with
                    {
                        NativeSessionId = linkedNative,
                        NativeLoadTimestamp = collected.Evidence.HeaderTimestamp
                    };
            }
            catch (LmuPersistenceException ex)
            {
                return await FinalizeAsync(run, LmuRunStatus.Failed, $"Evidence archive failed: {ex.Message}", ct).ConfigureAwait(false);
            }

            run = UpsertSession(run, new LmuRunSession
            {
                Kind = sessionRequest.Kind,
                Status = LmuRunSessionStatus.Collected,
                Evidence = archivedEvidence,
                Result = collected.Result,
                PostChecks = collected.PostChecks.ToList(),
            });

            // Persist after each session so a restart can resume from the last collected session.
            run = run with { Status = LmuRunStatus.AwaitingResult };
            await PersistAsync(run, ct).ConfigureAwait(false);
        }

        var anyDnf = run.Sessions.Any(s => s.Result?.DidNotFinish == true);
        var anyMismatch = run.Sessions.Any(s => s.PostChecks.Any(c => c.Status == LmuCheckStatus.Mismatch));

        if (anyDnf || anyMismatch)
        {
            return await FinalizeAsync(run, LmuRunStatus.PendingReview,
                "Review required: a DNF or a read-back mismatch was observed. No settlement performed.", ct).ConfigureAwait(false);
        }

        return await FinalizeAsync(run, LmuRunStatus.EvidenceCaptured, null, ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitForReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var status = await _bridge.ProbeAsync(ct).ConfigureAwait(false);
            if (status.Running)
                return true;
            await Task.Delay(ReadinessPollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// Setup is proven only when the bridge reports <see cref="LmuWeekendSetupReport.Ok"/> and EACH
    /// of the six key read-backs is present AND <c>Verified</c>; a missing key is a failure, not a
    /// vacuous pass. The bridge only reports facts; this is where they become a hard gate.
    /// Weather/Road/Participants rows are ignored here and remain report-only.
    /// </summary>
    private static string? EvaluateSetup(LmuWeekendSetupReport report)
    {
        if (!report.Ok)
        {
            var step = report.Steps.LastOrDefault(s => !s.Ok);
            return step is null ? "Setup failed." : $"Setup failed: {step.Name} — {step.Detail}";
        }

        var keyChecks = report.Checks
            .Where(c => KeyChecks.Contains(c.Name))
            .GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var missing = KeyChecks.Where(name => !keyChecks.ContainsKey(name)).ToList();
        var bad = keyChecks.Values.SelectMany(list => list)
            .Where(c => c.Status != LmuCheckStatus.Verified)
            .ToList();

        if (missing.Count == 0 && bad.Count == 0)
            return null;

        var parts = new List<string>();
        if (missing.Count > 0)
            parts.Add("missing read-back(s): " + string.Join(", ", missing));
        if (bad.Count > 0)
            parts.Add(string.Join("; ", bad.Select(c => $"{c.Name}: {c.Status} (expected '{c.Expected}', actual '{c.Actual}')")));

        return $"Setup read-backs were not verified: {string.Join("; ", parts)}";
    }

    private async Task<LmuRun> OnCancelledAsync(CancellationToken ct, string? adoptedRunId)
    {
        if (adoptedRunId is null)
            throw new OperationCanceledException(ct); // nothing adopted; propagate cancellation

        var status = _abandonReason is not null ? LmuRunStatus.Abandoned : LmuRunStatus.Interrupted;
        var detail = _abandonReason ?? (ct.IsCancellationRequested ? "Cancelled." : "Cancelled by user.");
        return await FinalizeLatestAsync(status, detail, adoptedRunId).ConfigureAwait(false);
    }

    private async Task<LmuRun> OnFailedAsync(Exception ex, string? adoptedRunId)
    {
        // No mutation before this operation adopted (created) a run: a pre-adoption failure must
        // not touch any other process's (or a stale) unresolved run.
        if (adoptedRunId is null)
            throw new LmuAutomationException($"Automation failed: {ex.Message}", ex);

        // Durably finalize ONLY the run this operation adopted, using a non-cancelled token so the
        // operation's own cancellation cannot defeat the cleanup.
        var latest = await _runStore.LoadAsync(CancellationToken.None).ConfigureAwait(false) ?? _current;
        if (latest is null || latest.RunId != adoptedRunId || !latest.IsUnresolved)
            throw new LmuAutomationException($"Automation failed: {ex.Message}", ex);

        try
        {
            return await FinalizeAsync(latest, LmuRunStatus.Failed, $"Automation failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
        catch (LmuPersistenceException persistenceEx)
        {
            // A storage failure must be surfaced — never claim durable finalization we did not achieve.
            throw new LmuAutomationException(
                $"Automation failed ({ex.Message}) and the Failed state could not be durably persisted: {persistenceEx.Message}", ex);
        }
    }

    private async Task<LmuRun> FinalizeLatestAsync(LmuRunStatus status, string detail, string adoptedRunId)
    {
        var latest = await _runStore.LoadAsync(CancellationToken.None).ConfigureAwait(false) ?? _current;
        if (latest is null || latest.RunId != adoptedRunId || !latest.IsUnresolved)
            return latest ?? throw new LmuAutomationException("No active run to finalize.");
        return await FinalizeAsync(latest, status, detail, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<LmuRun> FinalizeAsync(LmuRun run, LmuRunStatus status, string? detail, CancellationToken ct)
    {
        var final = run with { Status = status, Detail = detail ?? run.Detail };
        await PersistAsync(final, ct).ConfigureAwait(false);
        return final;
    }

    private async Task PersistAsync(LmuRun run, CancellationToken ct)
    {
        // Formal snapshots retain candidate references BEFORE the replaceable latest-run file.
        // Failure here blocks the next effect; failure afterwards may leave a checkpoint ahead of
        // latest, which reconciliation must display as uncertainty, never an instruction to load.
        if (_checkpointObserver is not null)
            await _checkpointObserver(run, ct).ConfigureAwait(false);
        await _runStore.SaveAsync(run, ct).ConfigureAwait(false);
        _current = run;
        NotifyChanged(run);
    }

    private void NotifyChanged(LmuRun run)
    {
        foreach (var subscriber in Changed?.GetInvocationList() ?? [])
        {
            try { ((EventHandler<LmuRun>)subscriber)(this, run); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("LMU run notification failed: {0}", error); }
        }
    }

    private static LmuRun UpsertSession(LmuRun run, LmuRunSession record)
    {
        var sessions = run.Sessions.Where(s => s.Kind != record.Kind).ToList();
        sessions.Add(record);
        sessions.Sort((a, b) => ((int)a.Kind).CompareTo((int)b.Kind));
        return run with { Sessions = sessions };
    }

    private static LmuRunRequestSnapshot Snapshot(LmuWeekendSetupRequest request) => new(
        Season: request.Season ?? string.Empty,
        TrackAssetId: request.TrackAssetId,
        CarAssetId: request.CarAssetId,
        CarClass: request.CarClass,
        GridClasses: request.GridClasses.ToList(),
        ParticipantCount: request.ParticipantCount,
        AiDifficulty: request.AiDifficulty,
        WearMultiplier: request.WearMultiplier,
        Sessions: request.Sessions.Select(s => new LmuRunSessionRequest(s.Kind, s.Length)).ToList(),
        GridMode: request.GridMode) { Rules = request.Rules };

    /// <summary>Normalizes the configured install directory to an absolute path, or throws.</summary>
    private static string ResolveInstallDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            throw new LmuAutomationException("LMU install directory is not configured.");

        string full;
        try
        {
            full = Path.GetFullPath(configured);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LmuAutomationException($"LMU install directory '{configured}' is not a valid path.", ex);
        }

        if (!Directory.Exists(full))
            throw new LmuAutomationException($"LMU install directory '{full}' does not exist.");
        return full;
    }

    private static DateTime ToLocalFloor(DateTime utc) =>
        utc.Kind == DateTimeKind.Utc ? utc.ToLocalTime() : utc;

    private async Task EnsureOperationGuardAsync(CancellationToken ct, bool loading = false)
    {
        if (loading) EnsureLoadingCompatible();
        if (_operationGuard is null) return;
        var reason = await _operationGuard(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(reason))
            throw new LmuAutomationPreAdmissionException(reason);
    }

    private void EnsureLoadingCompatible()
    {
        if (_launcher.AutomationBlockReason is { } blocked)
            throw new LmuAutomationPreAdmissionException(blocked);
    }

    // ---- cross-process operation lease -------------------------------------

    /// <summary>Acquires the exclusive cross-process operation lease or throws on timeout.</summary>
    private async Task<IDisposable> AcquireOperationLeaseAsync(CancellationToken ct)
    {
        return await TryAcquireOperationLeaseAsync(ct, _operationLeaseTimeout).ConfigureAwait(false)
            ?? throw new LmuAutomationPreAdmissionException(
                "Another process is running an LMU automation operation; try again shortly.");
    }

    /// <summary>Best-effort acquisition of the cross-process operation lease, or null on timeout.</summary>
    private async Task<IDisposable?> TryAcquireOperationLeaseAsync(CancellationToken ct, TimeSpan timeout)
    {
        Directory.CreateDirectory(_runStore.DirectoryPath);
        var lockDirectory = Path.GetDirectoryName(_operationLockPath);
        if (!string.IsNullOrWhiteSpace(lockDirectory))
            Directory.CreateDirectory(lockDirectory);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fs = new FileStream(_operationLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return new OperationLease(fs);
            }
            catch (IOException)
            {
                if (sw.Elapsed >= timeout)
                    return null;
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    private sealed class OperationLease : IDisposable
    {
        private readonly FileStream _stream;
        public OperationLease(FileStream stream) => _stream = stream;
        public void Dispose() => _stream.Dispose();
    }
}
