#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Lmu.Availability;

namespace LMUPowerPack.App.Ui.Official;

/// <summary>One completed boundary operation: the fresh projection plus a verbatim status text.</summary>
public sealed record OfficialOperationResult(OfficialWorkspace Workspace, string? Message, bool WeekendReady = false);

/// <summary>
/// Application boundary for the official slice. Every mutating call re-reads the formal snapshot
/// first, so the caller never supplies a revision or a trusted chain. Long-running work belongs to
/// <see cref="OfficialSessionController"/>, not to a component lifecycle.
/// </summary>
public interface IOfficialUiOperations
{
    Task<OfficialWorkspace> LoadAsync(CareerId? selected, CancellationToken ct = default);
    Task<OfficialOperationResult> CreateCareerAsync(CancellationToken ct = default);
    Task<OfficialOperationResult> BeginAttemptAsync(CareerId careerId, EventId eventId,
        IReadOnlyList<SessionKind> sessions, CancellationToken ct = default);
    Task<OfficialOperationResult> StartEligibleAsync(CareerId careerId, bool launchIfNotRunning,
        CancellationToken ct = default);
    Task<OfficialOperationResult> RefreshSavesAsync(CareerId careerId, Guid requestId, CancellationToken ct = default);
    Task<OfficialOperationResult> DecideSaveAsync(CareerId careerId, SessionId sessionId,
        OfficialSaveDecisionKind decision, string reason, Guid requestId, CancellationToken ct = default);
    Task<OfficialOperationResult> BeginObservationAsync(CareerId careerId, SessionId sessionId, Guid requestId,
        CancellationToken ct = default);
    Task<OfficialOperationResult> CaptureResumeAsync(CareerId careerId, SessionId sessionId, Guid requestId,
        CancellationToken ct = default);
    Task<OfficialOperationResult> AssessFinalityAsync(CareerId careerId, SessionId sessionId, Guid requestId,
        CancellationToken ct = default);
    Task<OfficialOperationResult> LoadSavedRaceAsync(OfficialSaveLoadIntent intent, CancellationToken ct = default) =>
        Task.FromException<OfficialOperationResult>(new NotSupportedException("Saved-race loader is not configured."));
    Task<OfficialOperationResult> ContinueWeekendAsync(CareerId careerId, AttemptId attemptId, CancellationToken ct = default) =>
        Task.FromException<OfficialOperationResult>(new NotSupportedException("Weekend continuation is not configured."));
    Task<OfficialOperationResult> VerifyReviewsAsync(CareerId careerId, CancellationToken ct = default) =>
        Task.FromException<OfficialOperationResult>(new NotSupportedException("Review service is not configured."));
    Task<OfficialOperationResult> DecideReviewAsync(CareerId careerId, OfficialReviewDecisionRequest request, CancellationToken ct = default) =>
        Task.FromException<OfficialOperationResult>(new NotSupportedException("Review service is not configured."));
}

public sealed class OfficialUiOperations(
    OfficialCareerStore careers,
    OfficialEntryService entry,
    OfficialRunService runs,
    OfficialFinalityService finality,
    IOfficialContentSource content,
    IOfficialFixtureActions fixture,
    OfficialSaveLoadService? saveLoader = null,
    OfficialReviewService? reviews = null,
    CareerSessionController? sessions = null,
    ILmuReadOnlyHttp? live = null) : IOfficialUiOperations
{
    // Never offer a persisted pre-restart confirmation as a fresh UI load confirmation.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(CareerId, string), byte> _freshRefreshes = new();
    public async Task<OfficialWorkspace> LoadAsync(CareerId? selected, CancellationToken ct = default) =>
        await ProjectAsync(selected, ct).ConfigureAwait(false);

    public async Task<OfficialOperationResult> CreateCareerAsync(CancellationToken ct = default)
    {
        var availability = content.Resolve();
        if (!availability.IsConfigured)
            return new(await ProjectAsync(null, ct).ConfigureAwait(false), availability.Reason);
        var id = new CareerId("official-" + Guid.NewGuid().ToString("N")[..12]);
        var ownership = availability.IsIntegrationFixture ? SyntheticFixture.FreeOwnership : Ownership.Empty;
        var created = await careers.CreateAsync(id, ownership, ct).ConfigureAwait(false);
        return new(await ProjectAsync(created.Career.Id, ct).ConfigureAwait(false),
            availability.IsIntegrationFixture
                ? $"{IntegrationFixtureContentSource.ReasonText}. Local fixture career created; no reward path is enabled."
                : "Formal career created locally. No rewards, stars or settlement were written.");
    }

    public async Task<OfficialOperationResult> BeginAttemptAsync(CareerId careerId, EventId eventId,
        IReadOnlyList<SessionKind> sessions, CancellationToken ct = default)
    {
        var availability = content.Resolve();
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        if (!availability.IsConfigured)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), availability.Reason);
        if (availability.Catalog.TryGet(eventId) is null)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "The selected event is not present in the configured official content; nothing was bound.");
        var result = await entry.BeginAsync(careerId, eventId, sessions, "official-p3-v0.5", snapshot.Revision, ct)
            .ConfigureAwait(false);
        var message = result switch
        {
            OfficialEntryResult.Bound => "Pre-race binding stored. No LMU request was sent and no dispatch exists yet.",
            OfficialEntryResult.Locked locked => "Entry is locked: " + string.Join(", ", locked.Reasons),
            OfficialEntryResult.Busy busy => $"Another formal attempt is active for career {busy.OwnerCareerId}.",
            OfficialEntryResult.Invalid invalid => invalid.Reason,
            _ => "Entry result is unknown."
        };
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), message);
    }

    public async Task<OfficialOperationResult> StartEligibleAsync(CareerId careerId, bool launchIfNotRunning,
        CancellationToken ct = default)
    {
        var availability = content.Resolve();
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        if (!availability.IsConfigured || !availability.IsIntegrationFixture || !fixture.IsAvailable)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "Starting an official dispatch requires authored content and an explicit eligibility profile. "
                + "This build has none, so no dispatch reservation was created.");
        if (snapshot.ActiveBinding is not { } binding)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "A dispatch reservation requires a pre-race binding first.");
        var run = await runs.StartEligibleAsync(careerId, binding.AttemptId, fixture.CreateRequest(binding),
            fixture.CreateControl(binding), launchIfNotRunning, snapshot.Revision, ct).ConfigureAwait(false);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
            $"{IntegrationFixtureContentSource.ReasonText}. Dispatch reserved and the simulated weekend was collected; "
            + $"run {run.RunId} status {run.Status}.");
    }

    public async Task<OfficialOperationResult> RefreshSavesAsync(CareerId careerId, Guid requestId,
        CancellationToken ct = default)
    {
        if (runs.IsConfiguring)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), "Wait for LMU setup/loading to finish before refreshing saves.");
        if (sessions is not null) await sessions.PauseObservationAsync(careerId).ConfigureAwait(false);
        var beforePause = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        if (beforePause.ActiveExecution is { } active)
            await runs.StopMonitoringForAttemptCloseAsync(active.RunId, ct).ConfigureAwait(false);
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        var attemptId = RequireAttemptId(snapshot);
        var result = await finality.RefreshSavesAsync(careerId, attemptId, requestId, snapshot.Revision, ct)
            .ConfigureAwait(false);
        if (result.RefreshId is { } refreshId && result.Status != OfficialFinalityStatus.Blocked)
            _freshRefreshes.TryAdd((careerId, refreshId), 0);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), result.Reason);
    }

    public async Task<OfficialOperationResult> DecideSaveAsync(CareerId careerId, SessionId sessionId,
        OfficialSaveDecisionKind decision, string reason, Guid requestId, CancellationToken ct = default)
    {
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        var attemptId = RequireAttemptId(snapshot);
        var refresh = snapshot.Finality?.Refreshes
            .Where(record => record.Matches.Any(match => match.SessionId == sessionId))
            .LastOrDefault();
        if (refresh is null)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "Refresh the save list before recording a decision.");
        if (!await CanRecordCheckpointAsync(snapshot, ct).ConfigureAwait(false))
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "Return to LMU's main menu before recording a save decision.");
        var result = await finality.DecideSaveAsync(careerId, attemptId, sessionId, requestId, snapshot.Revision,
            refresh.RefreshId, decision, reason, ct).ConfigureAwait(false);
        if (sessions is not null && decision == OfficialSaveDecisionKind.SaveProgress && result.Status != OfficialFinalityStatus.Blocked)
        {
            var saved = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
            if (saved.Finality?.SaveDecisions.Any(d => d.SessionId == sessionId && d.Decision == decision) == true
                && saved.Finality.CurrentObservationFor(sessionId) is null)
                await finality.BeginResumeObservationAsync(careerId, attemptId, sessionId, Guid.NewGuid(), saved.Revision, ct).ConfigureAwait(false);
        }
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), result.Reason);
    }

    public async Task<OfficialOperationResult> BeginObservationAsync(CareerId careerId, SessionId sessionId,
        Guid requestId, CancellationToken ct = default)
    {
        var workspace = await ProjectAsync(careerId, ct).ConfigureAwait(false);
        if (!workspace.ActionsFor(sessionId).CanObserve)
            return new(workspace, workspace.ActionsFor(sessionId).Reason);
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        var attemptId = RequireAttemptId(snapshot);
        if (!await CanRecordCheckpointAsync(snapshot, ct).ConfigureAwait(false))
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "Return to LMU's main menu before recording a new resume baseline.");
        var result = await finality.BeginResumeObservationAsync(careerId, attemptId, sessionId, requestId,
            snapshot.Revision, ct).ConfigureAwait(false);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), result.Reason);
    }

    public async Task<OfficialOperationResult> CaptureResumeAsync(CareerId careerId, SessionId sessionId,
        Guid requestId, CancellationToken ct = default)
    {
        var workspace = await ProjectAsync(careerId, ct).ConfigureAwait(false);
        if (!workspace.ActionsFor(sessionId).CanCapture)
            return new(workspace, workspace.ActionsFor(sessionId).Reason);
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        var attemptId = RequireAttemptId(snapshot);
        var observation = snapshot.Finality?.CurrentObservationFor(sessionId);
        if (observation is null)
            return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                "Begin resume observation before capturing resumed evidence.");
        var result = await finality.CaptureResumeEvidenceAsync(careerId, attemptId, sessionId, requestId,
            observation.ObservationId, snapshot.Revision, ct).ConfigureAwait(false);
        if (result.Status != OfficialFinalityStatus.Blocked && snapshot.ActiveExecution?.ResumeLoad is not null)
            await runs.WithAttemptCloseLeaseAsync(async token =>
            {
                await runs.RetainFirstResumeResultAsync(careerId, attemptId, sessionId, finality.EvidenceStore, token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), result.Reason);
    }

    public async Task<OfficialOperationResult> AssessFinalityAsync(CareerId careerId, SessionId sessionId,
        Guid requestId, CancellationToken ct = default)
    {
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        var attemptId = RequireAttemptId(snapshot);
        var result = await finality.AssessNormalFinalityAsync(careerId, attemptId, sessionId, requestId,
            snapshot.Revision, ct).ConfigureAwait(false);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), result.Reason);
    }

    public Task<OfficialOperationResult> LoadSavedRaceAsync(OfficialSaveLoadIntent intent, CancellationToken ct = default) =>
        LoadSavedRaceCoreAsync(intent, ct);

    private async Task<OfficialOperationResult> LoadSavedRaceCoreAsync(OfficialSaveLoadIntent intent, CancellationToken ct)
    {
        var workspace = await ProjectAsync(intent.CareerId, ct).ConfigureAwait(false);
        if (workspace.Revision != intent.Revision || workspace.Binding?.AttemptId != intent.AttemptId
            || workspace.RunId != intent.RunId || !workspace.ActionsFor(intent.SessionId).CanLoad)
            return new(workspace, "The load confirmation is stale or the resume baseline/save is unavailable. Refresh first.");
        if (saveLoader is null) return new(workspace, "Saved-race loading is not configured.");
        var result = await saveLoader.LoadAsync(intent, ct).ConfigureAwait(false);
        if (result.Status == OfficialSaveLoadStatus.Submitted)
        {
            result = await saveLoader.ConfirmLoadedAsync(intent, ct).ConfigureAwait(false);
            if (result.Status == OfficialSaveLoadStatus.Restored && !runs.ManualResultChecks)
            {
                sessions?.ResumeObservation(intent.CareerId, intent.AttemptId);
            }
        }
        return new(await ProjectAsync(intent.CareerId, ct).ConfigureAwait(false),
            result.Status == OfficialSaveLoadStatus.Restored && runs.ManualResultChecks
                ? "Saved weekend loaded. Click Drive yourself in LMU; return to check results." : result.Reason,
            WeekendReady: result.Status == OfficialSaveLoadStatus.Restored);
    }

    /// <summary>One user click, in place: attach to the exact loaded weekend, or restore its unique
    /// retained save from the idle menu. Never launches LMU, creates a weekend or starts driving.</summary>
    public async Task<OfficialOperationResult> ContinueWeekendAsync(CareerId careerId, AttemptId attemptId, CancellationToken ct = default)
    {
        async Task<OfficialOperationResult> Block(string reason) => new(await ProjectAsync(careerId, ct).ConfigureAwait(false), reason);
        OfficialRunReconciliationSnapshot reconciled;
        try { reconciled = await runs.ReconcileContinuationAsync(careerId, attemptId, ct).ConfigureAwait(false); }
        catch (LmuAutomationPreAdmissionException ex) { return await Block(ex.Message); }
        var snapshot = reconciled.Career;
        if (snapshot.SyntheticFixture || snapshot.ActiveBinding is not { } binding || binding.AttemptId != attemptId
            || snapshot.ActiveExecution is not { NativeSessionId: > 0 } execution || execution.AttemptId != attemptId
            || reconciled.Reconciliation.Status != OfficialReconciliationStatus.LinkedRunAvailable)
            return await Block("No exactly linked, native-bound weekend is available to continue.");
        if (live is null) return await Block("LMU live-state checking is unavailable. Nothing was changed.");
        var state = await CareerContinueLiveState.InspectAsync(live, execution.ResumeLoad?.NativeSessionId ?? execution.NativeSessionId.Value, ct).ConfigureAwait(false);
        if (state.Location == CareerContinueLocation.Blocked) return await Block(state.Reason);
        var latest = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        if (latest.ActiveBinding?.AttemptId != attemptId || latest.ActiveBinding.StageId != binding.StageId
            || latest.ActiveExecution?.RunId != execution.RunId)
            return await Block("The active weekend changed while checking LMU. Click Continue again.");
        if (state.Location == CareerContinueLocation.CurrentWeekend)
        {
            if (runs.ManualResultChecks)
                return new(await ProjectAsync(careerId, ct).ConfigureAwait(false),
                    "This weekend is loaded in LMU. Click Drive yourself; return to the app to check results.", WeekendReady: true);
            if (sessions is null) return await Block("Result observation is not configured. Nothing was changed.");
            var operation = sessions.State.Operation;
            var watchingThis = operation == "dispatch:" + careerId.Value
                || operation.StartsWith("dispatch:" + careerId.Value + ":", StringComparison.Ordinal)
                || operation == $"dispatch:observe:{careerId.Value}:{attemptId.Value}";
            if (sessions.IsBusy ? !watchingThis : !sessions.ResumeObservation(careerId, attemptId))
                return await Block("Another app operation is running. Wait before continuing this weekend.");
            return await Block("This weekend is ready in LMU. Result observation is active; click Drive in LMU to continue driving.");
        }

        if (saveLoader?.IsEnabled != true) return await Block("Saved-weekend loading is unavailable. No new weekend was started.");
        var refreshed = await RefreshSavesAsync(careerId, Guid.NewGuid(), ct).ConfigureAwait(false);
        var workspace = refreshed.Workspace;
        if (workspace.Binding?.AttemptId != attemptId || workspace.Binding.StageId != binding.StageId || workspace.RunId != execution.RunId)
            return await Block("The active weekend changed. No save was loaded.");
        var matches = workspace.LastRefresh?.Matches.Where(m => m.CanSaveProgress
            && workspace.Binding.Sessions.Any(s => s.SessionId == m.SessionId)
            && workspace.FinalityFor(m.SessionId) is null && !workspace.HasFinalDnf).ToArray() ?? [];
        if (matches.Length != 1)
            return await Block(matches.Length == 0 ? "No unique matching save is available. Save this weekend in LMU before exiting; no new race was created."
                : "More than one session save matches this weekend. No save was chosen automatically.");
        var match = matches[0];
        if (workspace.DecisionFor(match.SessionId) is not { Decision: OfficialSaveDecisionKind.SaveProgress } decision
            || decision.SaveSha256 != match.MatchedSha256)
        {
            var retained = await DecideSaveAsync(careerId, match.SessionId, OfficialSaveDecisionKind.SaveProgress,
                "User clicked Continue weekend to restore this attempt's unique matching save.", Guid.NewGuid(), ct).ConfigureAwait(false);
            workspace = retained.Workspace;
            if (workspace.DecisionFor(match.SessionId)?.SaveSha256 != match.MatchedSha256) return retained;
        }
        if (workspace.ObservationFor(match.SessionId) is null || workspace.BranchFor(match.SessionId) is not null)
            workspace = (await BeginObservationAsync(careerId, match.SessionId, Guid.NewGuid(), ct).ConfigureAwait(false)).Workspace;
        if (workspace.Binding?.AttemptId != attemptId || workspace.RunId != execution.RunId
            || !workspace.ActionsFor(match.SessionId).CanLoad || workspace.LastRefresh is not { } refresh
            || workspace.MatchFor(match.SessionId)?.MatchedSha256 is not { } sha)
            return await Block(workspace.ActionsFor(match.SessionId).Reason);
        var intent = new OfficialSaveLoadIntent(careerId, attemptId, match.SessionId, execution.RunId,
            workspace.Revision, refresh.RefreshId, sha);
        return await LoadSavedRaceCoreAsync(intent, ct).ConfigureAwait(false);
    }

    private async Task<bool> CanRecordCheckpointAsync(OfficialCareerSnapshot snapshot, CancellationToken ct)
    {
        if (live is null || snapshot.ActiveExecution?.NativeSessionId is not { } native) return true;
        // Retaining a checkpoint replaces the results baseline. Leave that baseline in place
        // while an in-game session can still produce results. Offline records can be reconciled.
        var state = await CareerContinueLiveState.InspectAsync(live, native, ct).ConfigureAwait(false);
        return state.Location == CareerContinueLocation.Idle || state.Unreachable;
    }

    private async Task<OfficialWorkspace> ProjectAsync(CareerId? selected, CancellationToken ct)
    {
        var availability = content.Resolve();
        var all = await careers.LoadAllAsync(ct).ConfigureAwait(false);
        var effective = selected;
        if (effective is null && all.Count > 0) effective = all[0].Career.Id;
        var current = effective is null ? null : all.SingleOrDefault(snapshot => snapshot.Career.Id == effective);
        var workspace = Project(availability, all, current);
        if (current is not null && workspace.LastRefresh is { } refresh)
            workspace = workspace with { LoadsAwaitingRefresh = refresh.Matches
                .Where(m => !_freshRefreshes.ContainsKey((current.Career.Id, refresh.RefreshId))
                    || saveLoader?.RequiresRefresh(current.Career.Id, m.SessionId, refresh.RefreshId) == true)
                .Select(m => m.SessionId).ToImmutableHashSet() };
        return workspace;
    }

    public async Task<OfficialOperationResult> VerifyReviewsAsync(CareerId careerId, CancellationToken ct = default)
    {
        if (reviews is null) return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), "Review service is not configured.");
        var snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        await reviews.CapturePendingAsync(careerId, snapshot.Revision, ct).ConfigureAwait(false);
        snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
        foreach (var review in snapshot.Reviews.Where(r => r.Status != OfficialReviewStatus.Rejected))
        {
            snapshot = await RequireSnapshotAsync(careerId, ct).ConfigureAwait(false);
            await reviews.VerifyAsync(careerId, review.Id, snapshot.Revision, ct).ConfigureAwait(false);
        }
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), "Review evidence checked. No settlement, points or rewards were authorized.");
    }

    public async Task<OfficialOperationResult> DecideReviewAsync(CareerId careerId, OfficialReviewDecisionRequest request, CancellationToken ct = default)
    {
        if (reviews is null) return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), "Review service is not configured.");
        await reviews.DecideAsync(careerId, request, ct).ConfigureAwait(false);
        return new(await ProjectAsync(careerId, ct).ConfigureAwait(false), "Review decision recorded only. No settlement, points or rewards were authorized.");
    }

    private static OfficialWorkspace Project(OfficialContentAvailability availability,
        IReadOnlyList<OfficialCareerSnapshot> all, OfficialCareerSnapshot? current)
    {
        var careers = all.Select(snapshot => new OfficialCareerView(
                snapshot.Career.Id, snapshot.Career.Grade, snapshot.Safety.GradeScore,
                snapshot.Career.OwnershipConfirmed, snapshot.Career.ClaimedGoals.Count,
                snapshot.SyntheticFixture, snapshot.ActiveBinding?.EventId, snapshot.ActiveBinding?.AttemptId))
            .OrderBy(view => view.CareerId.Value, StringComparer.Ordinal)
            .ToImmutableArray();
        if (current is null)
            return new(availability, careers, null, 0, null, false, null, null, [], null, [], [], [], [], []);

        var binding = current.ActiveBinding;
        var execution = current.ActiveExecution;
        var checkpoint = execution?.Checkpoint?.Sessions
            .Select(candidate => new OfficialCheckpointView(candidate.Kind, candidate.SessionId, candidate.Status,
                candidate.Evidence?.Sha256, candidate.Evidence?.Length, candidate.Reason))
            .ToImmutableArray() ?? [];
        var state = current.Finality;
        return new OfficialWorkspace(
            availability,
            careers,
            current.Career.Id,
            current.Revision,
            binding,
            execution is not null,
            execution?.RunId,
            execution?.Checkpoint?.Status,
            checkpoint,
            state?.Refreshes.LastOrDefault(),
            state?.SaveDecisions ?? [],
            state?.Observations ?? [],
            state?.Branches ?? [],
            state?.Finalities ?? [],
            current.Reviews.IsDefault ? [] : current.Reviews);
    }

    private async Task<OfficialCareerSnapshot> RequireSnapshotAsync(CareerId careerId, CancellationToken ct) =>
        await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
        ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
            "The formal career does not exist.");

    private static AttemptId RequireAttemptId(OfficialCareerSnapshot snapshot) =>
        snapshot.ActiveBinding?.AttemptId
        ?? throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
            "The formal career has no active pre-race binding.");
}
