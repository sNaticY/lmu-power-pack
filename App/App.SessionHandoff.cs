using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Settlement.Career;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace LMUPowerPack.App;

public partial class App
{
    private readonly SessionHandoffState sessionHandoff = new();
    private LmuRun? loadedSession => sessionHandoff.Loaded;
    private SessionLaunchSource loadedSessionKind => sessionHandoff.Source;
    private bool sessionChecking, focusSessionHandoff;
    private string sessionCheckMessage = "";
    private int observedWeekendReadyVersion;
    private bool readingOfficialSessionReady;
    private ElementReference sessionHandoffElement;
    private ElementReference sessionLoadingElement;
    private bool sessionLoadingRendered;
    private IJSObjectReference? sessionDialogModule;
    private LmuRestLoadingHandoff? loadingHandoff;

    private bool SessionLoading => sessionHandoff.Pending is not null;
    private bool SessionPreparing => SessionLoading && !sessionHandoff.GameLoading;

    private void SessionGameLoadingStarted(object? sender, LmuOfficialUiLoadReceipt receipt) =>
        _ = ObserveRefreshAsync("Session loading progress", () =>
        {
            if (!disposed && LmuCoordinator.ManualResultChecks && sessionHandoff.ObserveGameLoading())
            {
                OpenSessionHandoff();
                StateHasChanged();
            }
            return Task.CompletedTask;
        });

    private bool BeginSessionHandoff(SessionLaunchSource source) => sessionHandoff.Begin(source,
        source == SessionLaunchSource.Practice ? PracticeSession.Current?.RunId
        : source == SessionLaunchSource.Placement ? PlacementSession.Current?.RunId : lmuRun?.RunId);

    private async Task StartPlacementSessionAsync()
    {
        if (SessionUiBusy || careerCard?.Career is not { } career
            || !BeginSessionHandoff(SessionLaunchSource.Placement)) return;
        var car = PlacementCarId;
        StateHasChanged();
        await Task.Yield();
        try
        {
            await PlacementSession.StartAsync(career.CareerId, car, connectionCancellation.Token);
            if (PlacementSession.Current is { } run) ObserveLoadedSession(run, SessionLaunchSource.Placement);
        }
        finally { sessionHandoff.FinishLoading(SessionLaunchSource.Placement); }
    }

    private string SessionLoadingTitle
    {
        get
        {
            if (OfficialSession.IsLoading)
                return Text.T("Loading saved weekend…", "正在加载保存的赛事…");
            var run = practiceBusy || PracticeSession.IsBusy ? PracticeSession.Current
                : PlacementSession.IsBusy ? PlacementSession.Current : lmuRun;
            return run?.Status switch
            {
                LmuRunStatus.Launching => Text.T("Starting LMU…", "正在启动 LMU…"),
                LmuRunStatus.SettingUp when run.NativeSessionId is > 0 => Text.T("Loading session…", "正在加载赛事…"),
                _ => Text.T("Setting up session…", "正在设置比赛…")
            };
        }
    }

    // Loaded is not proof of driving. Waiting here performs no background result recovery or
    // connection/save probing. Only the player's check or explicit abandon exits the handoff.
    private bool PauseBackgroundSessionChecks => LmuCoordinator.ManualResultChecks
        && (SessionLoading || loadedSession is not null || sessionChecking);

    private void ObserveLoadedSession(LmuRun run, SessionLaunchSource source)
    {
        if (!LmuCoordinator.ManualResultChecks || !sessionHandoff.Ready(run, source)) return;
        OpenSessionHandoff();
    }

    private void OpenSessionHandoff()
    {
        sessionCheckMessage = "";
        sessionDialog = "";
        settingsOpen = false;
        focusSessionHandoff = true;
    }

    private async Task ObserveOfficialSessionReadyAsync()
    {
        var state = OfficialSession.State;
        if (!LmuCoordinator.ManualResultChecks || state.IsBusy || readingOfficialSessionReady) return;
        var confirmed = state.WeekendReadyVersion != observedWeekendReadyVersion;
        observedWeekendReadyVersion = state.WeekendReadyVersion;
        if (sessionHandoff.Pending != SessionLaunchSource.ContinueFormal || !confirmed && !sessionHandoff.GameLoading) return;
        if (state.Workspace?.RunId is not { } id) return;
        readingOfficialSessionReady = true;
        try
        {
            var run = await LmuRunStore.LoadAsync(connectionCancellation.Token);
            if (run?.RunId != id) return;
            lmuRun = run;
            if (!sessionHandoff.Ready(run, SessionLaunchSource.ContinueFormal, confirmedContinue: confirmed,
                continueConfirmationEnded: true)) return;
            OpenSessionHandoff();
            if (sessionHandoff.ContinueNeedsVerification)
                sessionCheckMessage = Show(string.IsNullOrEmpty(state.Error) ? state.Message : state.Error);
        }
        finally { readingOfficialSessionReady = false; }
    }

    private async Task FocusSessionHandoffAsync()
    {
        if (SessionPreparing)
        {
            if (sessionLoadingRendered) return;
            sessionLoadingRendered = true;
            sessionDialogModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./dialog.js");
            await sessionDialogModule.InvokeVoidAsync("focusModal", sessionLoadingElement);
            return;
        }
        sessionLoadingRendered = false;
        if (!focusSessionHandoff || !sessionHandoff.GameLoading && loadedSession is null) return;
        focusSessionHandoff = false;
        sessionDialogModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./dialog.js");
        await sessionDialogModule.InvokeVoidAsync("focusModal", sessionHandoffElement);
    }

    private async Task ContinueOfficialObservationAsync()
    {
        if (sessionChecking || SessionUiBusy || formalWorkspace?.Selected is not { Binding: { } binding } detail) return;
        if (!LmuCoordinator.ManualResultChecks)
        {
            CareerSession.ResumeObservation(detail.Summary.CareerId, binding.AttemptId);
            return;
        }

        sessionChecking = true;
        try
        {
            var run = await CareerCoordinator.ReadRunForStatusCheckAsync(detail.Summary.CareerId, binding.AttemptId,
                connectionCancellation.Token);
            if (run is null)
            {
                sessionDialog = Text.T("The stored run for this weekend could not be confirmed.", "无法确认本赛事周末的运行记录。");
                return;
            }
            if (!sessionHandoff.OpenStoredWeekendCheck(run)) return;
            OpenSessionHandoff();
        }
        catch (OperationCanceledException) when (connectionCancellation.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            sessionDialog = Text.T("The weekend status could not be checked. {0}", "无法检查本赛事周末的状态。{0}", ex.Message);
            return;
        }
        finally { sessionChecking = false; }
        await CheckLoadedSessionAsync();
    }

    private async Task CheckLoadedSessionAsync()
    {
        if (loadedSession is not { } session || sessionChecking || SessionUiBusy) return;
        sessionChecking = true;
        sessionCheckMessage = "";
        try
        {
            LmuRun? checkedRun;
            CareerId? checkedCareer = null;
            CareerBindingView? checkedBinding = null;
            CareerResumeState? savedProgress = null;
            CareerExecutionView? checkedExecution = null;
            string? checkWarning = null;
            if (loadedSessionKind == SessionLaunchSource.Practice)
            {
                checkedRun = await PracticeSession.CheckResultAsync(connectionCancellation.Token);
                if (checkedRun.Status == LmuRunStatus.EvidenceCaptured)
                    await PracticeResults.RecordAsync(checkedRun, careerCard?.Career?.CareerId);
            }
            else if (loadedSessionKind == SessionLaunchSource.Placement)
            {
                await PlacementSession.CheckResultAsync(connectionCancellation.Token);
                checkedRun = PlacementSession.Current;
            }
            else
            {
                var workspace = await CareerCoordinator.LoadAsync(formalWorkspace?.ActiveCareerId,
                    connectionCancellation.Token);
                var detail = workspace.Selected;
                if (detail?.Execution?.RunId != session.RunId || detail.Binding is not { } binding)
                {
                    sessionCheckMessage = Text.T("This weekend's attempt could not be confirmed. Your session remains open; try checking again.", "尚未确认此周末的赛事记录，遮罩会保留，请重新检查。");
                    return;
                }
                checkedCareer = detail.Summary.CareerId;
                checkedBinding = binding;
                if (loadedSessionKind == SessionLaunchSource.ContinueFormal
                    && detail.Execution is { RequiresResumeEvidence: true, AwaitingResumeResult: false })
                    await ObserveRefreshAsync("Recorded weekend recovery", () => SaveLoader.RecoverRecordedLoadAsync(
                        detail.Summary.CareerId, binding.AttemptId, RecordedTelemetry, connectionCancellation.Token));
                if (!CareerSession.ResumeObservation(detail.Summary.CareerId, binding.AttemptId))
                {
                    sessionCheckMessage = Text.T("Another session operation is running. Check the status again when it finishes.",
                        "正在处理另一项赛事操作，操作完成后可以重新检查状态。");
                    return;
                }
                await CareerSession.Completion;
                checkedRun = await LmuRunStore.LoadAsync(connectionCancellation.Token);
                await LoadFormalCareerWorkspaceAsync();
                savedProgress = await CareerCoordinator.GetResumeStateAsync(checkedCareer.Value, connectionCancellation.Token);
                checkedExecution = CareerSession.State.Workspace?.Selected?.Execution ?? detail.Execution;
                if (!string.IsNullOrEmpty(CareerSession.State.Error)
                    || CareerSession.State.Outcome is CareerOperationStatus.Blocked or CareerOperationStatus.Conflict)
                {
                    checkWarning = Show(string.IsNullOrEmpty(CareerSession.State.Error)
                        ? CareerSession.State.Message : CareerSession.State.Error);
                }
            }

            await LoadSessionHistoryAsync(checkedExecution);
            if (savedProgress?.MatchedSave is { } match && checkedExecution is { RequiresResumeEvidence: false } execution
                && execution.AttemptId == checkedBinding?.AttemptId
                && execution.Sessions.FirstOrDefault(s => s.SessionId == match.SessionId)?.EvidenceSha256 is { } sha
                && sessionHistory.Entries.Any(entry => entry.Sha256 == sha
                    && entry.Result.Player?.FinishStatus == "Finished Normally")) savedProgress = null;

            var outcome = sessionHandoff.CompleteCheck(checkedRun, checkedCareer, checkedBinding?.AttemptId, savedProgress,
                checkedExecution, sessionHistory.Entries);
            if (outcome != SessionCheckOutcome.NothingFound)
            {
                if (outcome == SessionCheckOutcome.SavedProgress) resumeState = savedProgress!;
                if (sessionHandoff.CanAutomaticallySettle && checkedCareer is { } career && checkedBinding is { } bindingToSettle)
                    await SettleCheckedWeekendAsync(career, bindingToSettle);
                return;
            }

            var qualifyingCollected = checkedRun?.Sessions.Any(s => s.Kind == SessionKind.Qualifying
                && s.Status == LmuRunSessionStatus.Collected) == true;
            sessionCheckMessage = savedProgress?.HasAmbiguousSaves == true
                ? Text.T("Multiple saves match this weekend. No single checkpoint could be confirmed. You can check again here.",
                    "检测到多个匹配此赛事周末的存档，暂时无法确认应使用哪一份。可以在这里重新检查。")
                : savedProgress?.HasIncompleteSaves == true
                ? Text.T("The latest save could not be verified. You can check again here.", "暂时无法核验最新存档，可以在这里重新检查。")
                : qualifyingCollected
                ? Text.T("Qualifying is recorded. No new result or matching save was found for this check. You can check again here.", "排位成绩已记录。本次检查尚未找到新的成绩或匹配存档，可以在这里重新检查。")
                : Text.T("No result or matching save was found yet. You can check again here.", "尚未检测到成绩或匹配存档，可以在这里重新检查。");
            if (!string.IsNullOrEmpty(checkWarning)) sessionCheckMessage += " " + checkWarning;
        }
        catch (OperationCanceledException) when (connectionCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            sessionCheckMessage = Text.T("The status check could not finish. Your progress is retained; try again. {0}",
                "本次状态检查未完成，赛事进度会保留，请重试。{0}", ex.Message);
        }
        finally
        {
            sessionChecking = false;
        }
    }

    private async Task SettleCheckedWeekendAsync(CareerId career, CareerBindingView binding)
    {
        if (disposed) return;
        if (!CareerSession.SettleAttempt(career, binding.AttemptId, binding.StageId, fromSessionCheck: true))
        {
            sessionHandoff.RecordSettlement(false, Text.T("Another session operation is running.", "正在处理另一项赛事操作。"));
            return;
        }

        await CareerSession.Completion;
        if (disposed) return;
        var state = CareerSession.State;
        var settled = state.Outcome is CareerOperationStatus.Succeeded or CareerOperationStatus.Replayed;
        sessionHandoff.RecordSettlement(settled, settled ? null
            : Show(string.IsNullOrEmpty(state.Error) ? state.Message : state.Error));
        if (settled && state.Workspace is { } workspace && workspace.SelectedCareerId == career
            && formalWorkspace?.SelectedCareerId == career)
            SetFormalWorkspace(workspace);
    }

    private async Task DismissSessionCheckAsync(bool viewResults)
    {
        if (sessionChecking || sessionHandoff.Notice is not { } notice) return;
        sessionHandoff.DismissNotice();
        if (notice.Source == SessionLaunchSource.Placement)
        {
            await ReloadFormalCareerWorkspaceAsync();
            return;
        }
        if (viewResults) await GoResults();
        else if (notice.Save is not null) await GoMap();
    }

    private async Task AbandonLoadedSessionAsync()
    {
        if (sessionChecking || SessionUiBusy || !sessionHandoff.Abandon()) return;
        sessionCheckMessage = "";
        if (sessionHandoff.CheckingStoredWeekend) return;
        await GoMap();
        formalActionMessage = Text.T("Session wait abandoned. Recorded results and saves are retained; continue or manage the weekend from the event panel.",
            "已放弃本次等待。已记录成绩和存档均保留，可在赛事面板继续或管理此周末。");
    }

}
