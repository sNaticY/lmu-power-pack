using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class CareerWeekendOperationsTests
{
    private static readonly CareerId Target = new("target-career");
    private static readonly CareerId Other = new("other-career");
    private static readonly AttemptId Attempt = new("active-attempt");
    private static readonly EventId Event = new("event-test");
    private static readonly FrozenWeekendIntent Intent = new(Target, Event, "car-test", 7);
    private static readonly FrozenWeekendIntent RestartIntent = Intent.WithExpectedSource(
        new WeekendStartDecision(WeekendStartDecisionKind.RestartWithoutSave, "", Target, Attempt));

    [Fact]
    public void Every_empty_failure_before_generation_is_restartable_regardless_of_error_wording()
    {
        var checkpoint = new OfficialRunCheckpoint(LmuRunStatus.Failed, DateTime.UtcNow, DateTime.UtcNow,
            "install", "results", [], [], "Setup failed: Official UI handoff — Season configuration failed.");
        Assert.True(OfficialCareerCoordinator.IsPreGenerationFailure(checkpoint));
        Assert.False(OfficialCareerCoordinator.IsPreGenerationFailure(checkpoint with { NativeSessionId = 123 }));
        Assert.True(OfficialCareerCoordinator.IsPreGenerationFailure(checkpoint with { Detail = "Generate save timed out" }));
        Assert.True(OfficialCareerCoordinator.IsPreGenerationFailure(checkpoint with
        { Detail = "The native main-menu handoff did not reach the uncached home route. Nothing was loaded." }));
    }

    [Fact]
    public async Task PrepareStart_restartable_same_event_requires_no_close_preview()
    {
        var previewCalls = 0;
        var service = Create(Workspace(Target, Target, Attempt, Event, nativeId: 123),
            restartable: true,
            preview: (_, _, _) => { previewCalls++; return Task.FromResult(new CloseAttemptPreview("should not preview")); });

        var decision = await service.PrepareStartAsync(Intent);

        Assert.Equal(WeekendStartDecisionKind.RestartWithoutSave, decision.Kind);
        Assert.Equal(Target, decision.ActiveCareerId);
        Assert.Equal(Attempt, decision.ActiveAttemptId);
        Assert.Equal(123, decision.NativeSessionId);
        Assert.Equal(0, previewCalls);
    }

    [Fact]
    public async Task PrepareStart_different_active_career_returns_the_frozen_close_preview()
    {
        var frozen = new CloseAttemptIntent(Other, Attempt, "run-other", "fingerprint");
        var service = Create(Workspace(Other, Other, Attempt, Event, nativeId: 123),
            restartable: true, hasSave: true,
            preview: (_, _, _) => Task.FromResult(new CloseAttemptPreview("close needed", frozen)));

        var decision = await service.PrepareStartAsync(Intent);

        Assert.Equal(WeekendStartDecisionKind.CloseRequired, decision.Kind);
        Assert.Equal(Other, decision.ActiveCareerId);
        Assert.Equal(Attempt, decision.ActiveAttemptId);
        Assert.Equal(frozen, decision.ClosePreview?.Intent);
    }

    [Fact]
    public async Task Failed_before_generation_can_restart_on_another_event()
    {
        var service = Create(Workspace(Target, Target, Attempt, new("old-event")),
            restartable: true, failedBeforeGeneration: true);
        var decision = await service.PrepareStartAsync(Intent);
        Assert.Equal(WeekendStartDecisionKind.RestartWithoutSave, decision.Kind);
    }

    [Fact]
    public async Task Previous_weekend_without_a_confirmed_save_restarts_without_a_warning()
    {
        var service = Create(Workspace(Other, Other, Attempt, Event), restartable: false);
        var decision = await service.PrepareStartAsync(Intent);
        Assert.Equal(WeekendStartDecisionKind.RestartWithoutSave, decision.Kind);
        Assert.Null(decision.ClosePreview);
    }

    [Fact]
    public async Task Recorded_unsettled_results_require_confirmation_before_switching_without_a_save()
    {
        var workspace = Workspace(Target, Target, Attempt, Event, nativeId: 123);
        var active = workspace.Selected!;
        workspace = workspace with { Selected = active with { Execution = active.Execution! with
        {
            RunStatus = "EvidenceCaptured",
            Sessions = [new(new("race"), SessionKind.Race, "Collected", "archive-sha")]
        } } };
        var service = Create(workspace, restartable: true);

        var decision = await service.PrepareStartAsync(Intent);

        Assert.Equal(WeekendStartDecisionKind.CloseRequired, decision.Kind);
        Assert.NotNull(decision.ClosePreview?.Intent);
        Assert.Contains("awaiting settlement", decision.Message);
    }

    [Fact]
    public async Task Start_closes_then_dispatches_the_frozen_weekend_only_after_close_succeeds()
    {
        var calls = new List<string>();
        var frozen = new CloseAttemptIntent(Target, Attempt, "run-target", "fingerprint");
        var closeId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var workspace = Workspace(Target, Target, Attempt, Event, nativeId: 123);
        var service = Create(workspace, restartable: true,
            preview: (career, attempt, _) =>
            {
                calls.Add("preview:" + career.Value + ":" + attempt.Value);
                return Task.FromResult(new CloseAttemptPreview("close needed", frozen));
            },
            close: (requestId, intent, _) =>
            {
                calls.Add("close:" + requestId);
                Assert.Equal(closeId, requestId);
                Assert.Equal(frozen, intent);
                return Task.FromResult(Result(requestId, Target, Attempt, workspace));
            },
            dispatch: (requestId, career, eventId, car, _) =>
            {
                calls.Add("dispatch:" + requestId + ":" + career.Value + ":" + eventId.Value + ":" + car);
                return Task.FromResult(Result(requestId, career, Attempt, workspace));
            },
            live: (_, _) => Task.FromResult(new CareerContinueLiveState(CareerContinueLocation.Idle, "idle")));

        var state = new CareerWeekendOperationState(RestartIntent, dispatchId, closeId);
        var result = await service.StartAsync(state);

        Assert.True(result.IsSuccess);
        Assert.Equal(["preview:target-career:active-attempt", "close:" + closeId,
            "dispatch:" + dispatchId + ":target-career:event-test:car-test"], calls);
    }

    [Fact]
    public async Task Start_does_not_close_when_lmu_is_not_idle()
    {
        var closeCalls = 0;
        var service = Create(Workspace(Target, Target, Attempt, Event, nativeId: 123), restartable: true,
            close: (requestId, _, _) => { closeCalls++; return Task.FromResult(Result(requestId, Target, Attempt, Workspace(Target, Target, Attempt, Event))); },
            live: (_, _) => Task.FromResult(new CareerContinueLiveState(CareerContinueLocation.CurrentWeekend,
                "This weekend is already loaded in LMU.")));

        var result = await service.StartAsync(new CareerWeekendOperationState(RestartIntent,
            Guid.NewGuid(), Guid.NewGuid()));

        Assert.False(result.IsSuccess);
        Assert.Contains("main menu", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, closeCalls);
    }

    [Fact]
    public async Task Start_does_not_auto_close_when_prepare_did_not_allow_restart()
    {
        var closeCalls = 0;
        var service = Create(Workspace(Target, Target, Attempt, Event, nativeId: 123), restartable: true,
            close: (requestId, _, _) => { closeCalls++; return Task.FromResult(Result(requestId, Target, Attempt, Workspace(Target, Target, Attempt, Event))); });

        var result = await service.StartAsync(new CareerWeekendOperationState(Intent,
            Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Equal(0, closeCalls);
    }

    [Fact]
    public async Task Start_returns_close_required_without_dispatching_when_state_changed()
    {
        var dispatchCalls = 0;
        var frozen = new CloseAttemptIntent(Other, Attempt, "run-other", "fingerprint");
        var service = Create(Workspace(Other, Other, Attempt, Event),
            restartable: false, hasSave: true,
            preview: (_, _, _) => Task.FromResult(new CloseAttemptPreview("close needed", frozen)),
            dispatch: (requestId, career, _, _, _) =>
            {
                dispatchCalls++;
                return Task.FromResult(Result(requestId, career, Attempt, Workspace(Other, Other, Attempt, Event)));
            });

        var result = await service.StartAsync(new CareerWeekendOperationState(Intent,
            Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Contains("close needed", result.Reason, StringComparison.Ordinal);
        Assert.Equal(0, dispatchCalls);
    }

    [Fact]
    public async Task Start_does_not_close_a_different_active_attempt_for_the_same_event()
    {
        var replacement = new AttemptId("replacement-attempt");
        var closeCalls = 0;
        var service = Create(Workspace(Target, Target, replacement, Event, nativeId: 123), restartable: true,
            close: (requestId, _, _) =>
            {
                closeCalls++;
                return Task.FromResult(Result(requestId, Target, replacement, Workspace(Target, Target, replacement, Event)));
            });
        var frozenStart = Intent.WithExpectedSource(new WeekendStartDecision(
            WeekendStartDecisionKind.RestartWithoutSave, "", Target, Attempt));

        var result = await service.StartAsync(new CareerWeekendOperationState(frozenStart,
            Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Equal(0, closeCalls);
    }

    [Fact]
    public async Task Start_retry_after_dispatch_throws_reuses_both_ids_and_does_not_close_again()
    {
        var closeCalls = 0;
        var dispatchCalls = 0;
        var closeId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var closeIds = new List<Guid>();
        var dispatchIds = new List<Guid>();
        var workspace = Workspace(Target, Target, Attempt, Event, nativeId: 123);
        var frozen = new CloseAttemptIntent(Target, Attempt, "run-target", "fingerprint");
        var service = Create(workspace, restartable: true,
            preview: (_, _, _) => Task.FromResult(new CloseAttemptPreview("close needed", frozen)),
            close: (requestId, _, _) =>
            {
                closeCalls++;
                closeIds.Add(requestId);
                return Task.FromResult(Result(requestId, Target, Attempt, workspace));
            },
            dispatch: (requestId, career, _, _, _) =>
            {
                dispatchCalls++;
                dispatchIds.Add(requestId);
                return dispatchCalls == 1
                    ? Task.FromException<CareerOperationResult>(new IOException("lost dispatch reply"))
                    : Task.FromResult(Result(requestId, career, Attempt, workspace));
            });
        var state = new CareerWeekendOperationState(RestartIntent, dispatchId, closeId);

        await Assert.ThrowsAsync<IOException>(() => service.StartAsync(state));
        var retried = await service.StartAsync(state);

        Assert.True(retried.IsSuccess);
        Assert.Equal(1, closeCalls);
        Assert.Equal([closeId], closeIds);
        Assert.Equal([dispatchId, dispatchId], dispatchIds);
        Assert.Equal(2, dispatchCalls);
    }

    [Fact]
    public async Task CloseAndStart_retry_after_dispatch_throws_reuses_both_ids_and_does_not_close_again()
    {
        var closeCalls = 0;
        var dispatchCalls = 0;
        var closeId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var closeIds = new List<Guid>();
        var dispatchIds = new List<Guid>();
        var workspace = Workspace(Target, Target, Attempt, Event);
        var closeIntent = new CloseAttemptIntent(Target, Attempt, "run-target", "fingerprint");
        var service = Create(workspace, restartable: false,
            close: (requestId, _, _) =>
            {
                closeCalls++;
                closeIds.Add(requestId);
                return Task.FromResult(Result(requestId, Target, Attempt, workspace));
            },
            dispatch: (requestId, career, _, _, _) =>
            {
                dispatchCalls++;
                dispatchIds.Add(requestId);
                return dispatchCalls == 1
                    ? Task.FromException<CareerOperationResult>(new IOException("lost dispatch reply"))
                    : Task.FromResult(Result(requestId, career, Attempt, workspace));
            });
        var state = new CareerWeekendOperationState(Intent, dispatchId, closeId, closeIntent);

        await Assert.ThrowsAsync<IOException>(() => service.CloseAndStartAsync(state));
        var retried = await service.CloseAndStartAsync(state);

        Assert.True(retried.IsSuccess);
        Assert.Equal(1, closeCalls);
        Assert.Equal([closeId], closeIds);
        Assert.Equal([dispatchId, dispatchId], dispatchIds);
        Assert.Equal(2, dispatchCalls);
    }

    [Fact]
    public async Task CloseAndStart_does_not_dispatch_after_a_failed_close()
    {
        var dispatchCalls = 0;
        var workspace = Workspace(Target, Target, Attempt, Event);
        var service = Create(workspace, restartable: false,
            close: (requestId, _, _) => Task.FromResult(
                new CareerOperationResult(CareerOperationStatus.Blocked, "close blocked", requestId,
                    Target, Attempt, null, workspace)),
            dispatch: (requestId, career, _, _, _) =>
            {
                dispatchCalls++;
                return Task.FromResult(Result(requestId, career, Attempt, workspace));
            });

        var closeIntent = new CloseAttemptIntent(Target, Attempt, "run", "fingerprint");
        var result = await service.CloseAndStartAsync(new CareerWeekendOperationState(Intent,
            Guid.NewGuid(), Guid.NewGuid(), closeIntent));

        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Equal(0, dispatchCalls);
    }

    [Fact]
    public void Permission_result_keeps_the_watching_weekend_difference()
    {
        var watching = CareerWeekendPermissions.Evaluate(
            enrollmentBusy: false, careerSessionBusy: true, careerSessionOperation: "dispatch:career:event:car",
            officialSessionBusy: false, practiceBusy: false, practiceServiceBusy: false, placementBusy: false,
            gt3Saving: false, nativeRecoveryChecking: false, closingAttempt: false, watchingWeekend: true,
            hasActiveCareer: true, isEnrolledSeriesWithoutBinding: false);
        Assert.True(watching.SessionUiBusy);
        Assert.False(watching.ResumeUiBusy);
        Assert.True(watching.CanManageExistingAttempt);
        Assert.True(watching.CanSwitchWeekend);

        // The run snapshot may lag behind dispatch; the operation still permits a safe switch preview.
        var staleRun = CareerWeekendPermissions.Evaluate(
            enrollmentBusy: false, careerSessionBusy: true, careerSessionOperation: "dispatch:career:event:car",
            officialSessionBusy: false, practiceBusy: false, practiceServiceBusy: false, placementBusy: false,
            gt3Saving: false, nativeRecoveryChecking: false, closingAttempt: false, watchingWeekend: false,
            hasActiveCareer: true, isEnrolledSeriesWithoutBinding: false);
        Assert.True(staleRun.SessionUiBusy);
        Assert.True(staleRun.ResumeUiBusy);
        Assert.True(staleRun.CanSwitchWeekend);

        var updating = CareerWeekendPermissions.Evaluate(
            enrollmentBusy: true, careerSessionBusy: true, careerSessionOperation: "dispatch:career:event:car",
            officialSessionBusy: false, practiceBusy: false, practiceServiceBusy: false, placementBusy: false,
            gt3Saving: false, nativeRecoveryChecking: false, closingAttempt: false, watchingWeekend: true,
            hasActiveCareer: true, isEnrolledSeriesWithoutBinding: false);
        Assert.True(updating.SessionUiBusy);
        Assert.False(updating.CanSwitchWeekend);

        var settling = CareerWeekendPermissions.Evaluate(
            enrollmentBusy: false, careerSessionBusy: true, careerSessionOperation: "settle:career:attempt",
            officialSessionBusy: false, practiceBusy: false, practiceServiceBusy: false, placementBusy: false,
            gt3Saving: false, nativeRecoveryChecking: false, closingAttempt: false, watchingWeekend: false,
            hasActiveCareer: true, isEnrolledSeriesWithoutBinding: false);
        Assert.True(settling.SessionUiBusy);
        Assert.True(settling.ResumeUiBusy);
        Assert.False(settling.CanManageExistingAttempt);
        Assert.False(settling.CanSwitchWeekend);
    }

    private static CareerWeekendOperations Create(
        CareerWorkspace workspace,
        bool restartable,
        Func<CareerId, AttemptId, CancellationToken, Task<CloseAttemptPreview>>? preview = null,
        Func<Guid, CloseAttemptIntent, CancellationToken, Task<CareerOperationResult>>? close = null,
        Func<Guid, CareerId, EventId, string, CancellationToken, Task<CareerOperationResult>>? dispatch = null,
        Func<long, CancellationToken, Task<CareerContinueLiveState>>? live = null,
        bool hasSave = false, bool failedBeforeGeneration = false) =>
        new(
            (selected, _) => Task.FromResult(workspace),
            preview ?? ((_, _, _) => Task.FromResult(new CloseAttemptPreview("close needed",
                new CloseAttemptIntent(workspace.ActiveCareerId ?? Target, Attempt, "run", "fingerprint")))),
            close ?? ((requestId, _, _) => Task.FromResult(Result(requestId, Target, Attempt, workspace))),
            dispatch ?? ((requestId, career, _, _, _) => Task.FromResult(Result(requestId, career, Attempt, workspace))),
            (career, _) => Task.FromResult(new CareerResumeState(career,
                workspace.Selected?.Summary.ActiveAttemptId ?? Attempt, hasSave, "resume")
            { CanRestartWithoutSave = restartable, FailedBeforeGeneration = failedBeforeGeneration }),
            live);

    private static CareerWorkspace Workspace(CareerId active, CareerId selected, AttemptId attempt,
        EventId eventId, long nativeId = 0)
    {
        var summary = new CareerSummary(selected, LicenseGrade.R, 2.5m, false, false, 7, attempt, eventId)
        {
            Entry = new("Test driver", 95, "Manual")
        };
        var eventView = new CareerEventView(eventId, "Monza", EventType.Single, LicenseGrade.R, 0, [], null, []);
        var execution = nativeId == 0 ? null : new CareerExecutionView(attempt, "run-" + selected.Value,
            DateTime.UtcNow, true, "setup", null, null, null, null, "NativeBound", null, [], nativeId);
        var detail = new CareerDetail(summary, null, eventView, [], null, execution, [], [], [], [], [], [], [], [],
            new CareerLifecycleView("Unknown", "No lifecycle proof.", []),
            TestEventContent.Content.ResolveExecutionMapping(), []);
        var availability = TestContentSource.Instance.Resolve();
        return new(availability, [summary], active, selected, detail, [eventView], CareerCapabilities.Current, []);
    }

    private static CareerOperationResult Result(Guid requestId, CareerId career, AttemptId? attempt,
        CareerWorkspace workspace) =>
        new(CareerOperationStatus.Succeeded, "exact reason", requestId, career, attempt, null, workspace);
}
