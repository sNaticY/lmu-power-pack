using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class CareerSessionControllerTests
{
    private static readonly CareerId Career = new("controller-career");
    private static readonly AttemptId Attempt = new("controller-attempt");

    [Fact]
    public async Task Duplicate_click_and_navigation_do_not_start_second_task_and_busy_clears()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var controller = Create(async (id, _, _) =>
        {
            Interlocked.Increment(ref calls); entered.TrySetResult(); await release.Task;
            return Result(id, CareerOperationStatus.Blocked);
        });
        Assert.True(controller.StartDispatch(Career));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.IsBusy);
        Assert.False(controller.StartDispatch(Career));
        Assert.False(controller.SettleAttempt(Career, Attempt));
        release.TrySetResult();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.IsBusy);
        Assert.Equal(1, calls);
        Assert.NotNull(controller.State.Workspace);
        Assert.Equal("exact coordinator reason", controller.State.Message);
    }

    [Fact]
    public async Task Lost_dispatch_response_reuses_request_but_returned_block_starts_new_retry_identity()
    {
        var ids = new List<Guid>();
        await using var controller = Create((id, _, _) =>
        {
            ids.Add(id);
            if (ids.Count == 1) throw new IOException("lost reply");
            return Task.FromResult(Result(id, CareerOperationStatus.Blocked));
        });
        Assert.True(controller.StartDispatch(Career)); await controller.Completion;
        Assert.Equal("lost reply", controller.State.Error);
        Assert.True(controller.StartDispatch(Career)); await controller.Completion;
        Assert.True(controller.StartDispatch(Career)); await controller.Completion;
        Assert.Equal(ids[0], ids[1]);
        Assert.NotEqual(ids[1], ids[2]);
        Assert.Empty(controller.State.Error);
    }

    [Fact]
    public async Task Settlement_steps_retain_attempt_identity_across_partial_failure_and_success()
    {
        var ids = new List<Guid>();
        await using var controller = new CareerSessionController((id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => { ids.Add(id); return Task.FromResult(Result(id)); },
            (_, _, _) => Task.FromResult(Result(Guid.Empty)));
        Assert.True(controller.SettleAttempt(Career, Attempt)); await controller.Completion;
        Assert.True(controller.SettleAttempt(Career, Attempt)); await controller.Completion;
        Assert.Equal(ids[0], ids[1]);
        Assert.NotEqual(OfficialCareerCoordinator.StepRequestId(ids[0], "race-finality"),
            OfficialCareerCoordinator.StepRequestId(ids[0], "settle:q"));
    }

    [Fact]
    public async Task Settlement_has_a_distinct_request_for_each_series_round()
    {
        var ids = new List<Guid>();
        await using var controller = new CareerSessionController((id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => { ids.Add(id); return Task.FromResult(Result(id)); },
            (_, _, _) => Task.FromResult(Result(Guid.Empty)));
        Assert.True(controller.SettleAttempt(Career, Attempt, new StageId("round-1"))); await controller.Completion;
        Assert.True(controller.SettleAttempt(Career, Attempt, new StageId("round-2"))); await controller.Completion;
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task Dispatch_and_lifecycle_verification_leave_settlement_pending()
    {
        var ids = new List<Guid>();
        await using var controller = new CareerSessionController((id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => { ids.Add(id); return Task.FromResult(Result(id)); },
            (_, _, _) => Task.FromResult(Result(Guid.Empty)));
        Assert.True(controller.StartDispatch(Career)); await controller.Completion;
        Assert.True(controller.RecordLifecycle(Career, Attempt)); await controller.Completion;
        Assert.Empty(ids);
        Assert.True(controller.SettleAttempt(Career, Attempt)); await controller.Completion;
        Assert.Single(ids);
    }

    [Fact]
    public async Task Failed_automatic_settlement_waits_for_a_manual_retry_with_same_identity()
    {
        var ids = new List<Guid>();
        await using var controller = new CareerSessionController((id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) =>
            {
                ids.Add(id);
                return Task.FromResult(Result(id, ids.Count == 1 ? CareerOperationStatus.Blocked : CareerOperationStatus.Succeeded));
            }, (_, _, _) => Task.FromResult(Result(Guid.Empty)));
        Assert.True(controller.SettleAttempt(Career, Attempt, fromSessionCheck: true));
        await controller.Completion;
        Assert.Equal(CareerOperationStatus.Blocked, controller.State.Outcome);
        Assert.True(controller.State.ManualResultCheck);
        Assert.Equal("exact coordinator reason", controller.State.Message);
        Assert.Single(ids);
        Assert.True(controller.SettleAttempt(Career, Attempt));
        await controller.Completion;
        Assert.Equal(CareerOperationStatus.Succeeded, controller.State.Outcome);
        Assert.False(controller.State.ManualResultCheck);
        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public async Task Busy_observation_leaves_settlement_available_after_it_finishes()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = Create(async (id, _, _) => { await release.Task; return Result(id); });
        Assert.True(controller.StartDispatch(Career));
        Assert.False(controller.SettleAttempt(Career, Attempt));
        release.TrySetResult();
        await controller.Completion;
        Assert.True(controller.SettleAttempt(Career, Attempt));
        await controller.Completion;
        Assert.Equal(CareerOperationStatus.Succeeded, controller.State.Outcome);
    }

    [Fact]
    public async Task Shutdown_cancels_and_awaits_task_and_detached_subscriber_cannot_fault_it()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = Create(async (_, _, ct) =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });
        controller.Changed += (_, _) => throw new InvalidOperationException("detached view");
        Assert.True(controller.StartDispatch(Career));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = controller.DisposeAsync().AsTask();
        var second = controller.DisposeAsync().AsTask();
        Assert.Same(first, second);
        await first;
        Assert.False(controller.IsBusy);
        Assert.False(controller.StartDispatch(Career));
        Assert.Empty(controller.State.Error);
    }

    [Fact]
    public async Task Pause_stops_only_the_matching_observer_without_disposing_or_reporting_a_dispatch_failure()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = Create(async (id, _, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return Result(id, CareerOperationStatus.Blocked);
        });
        Assert.True(controller.StartDispatch(Career));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await controller.PauseObservationAsync(new CareerId("another-career"));
        Assert.True(controller.IsBusy);
        await controller.PauseObservationAsync(Career).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.IsBusy);
        Assert.Null(controller.State.Outcome);
        Assert.Empty(controller.State.Error);
        Assert.Contains("paused", controller.State.Message);
        Assert.True(controller.StartDispatch(Career));
    }

    [Fact]
    public async Task High_level_start_routes_through_weekend_operations_with_frozen_identity()
    {
        var workspace = Result(Guid.Empty).Workspace;
        (CareerId Career, EventId Event, string Car)? dispatched = null;
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) => Task.FromResult(Result(requestId)),
            (requestId, career, eventId, car, _) =>
            {
                dispatched = (career, eventId, car);
                return Task.FromResult(Result(requestId));
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var eventId = new EventId("event-frozen");
        var intent = new FrozenWeekendIntent(Career, eventId, "car-frozen", 11);

        Assert.True(controller.StartWeekend(intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((Career, eventId, "car-frozen"), dispatched);
        Assert.Equal(CareerOperationStatus.Succeeded, controller.State.Outcome);
    }

    [Fact]
    public async Task High_level_start_refuses_a_second_frozen_start_while_busy()
    {
        var workspace = Result(Guid.Empty).Workspace;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) => Task.FromResult(Result(requestId)),
            async (requestId, _, _, _, _) => { entered.TrySetResult(); await release.Task; return Result(requestId); },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var intent = new FrozenWeekendIntent(Career, new EventId("event-frozen"), "car-frozen");

        Assert.True(controller.StartWeekend(intent));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.StartWeekend(intent));
        release.TrySetResult();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task High_level_close_and_start_uses_one_controller_task_for_both_steps()
    {
        var workspace = Result(Guid.Empty).Workspace;
        var calls = new List<string>();
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) =>
            {
                calls.Add("close:" + requestId);
                return Task.FromResult(Result(requestId));
            },
            (requestId, career, eventId, car, _) =>
            {
                calls.Add("dispatch:" + requestId + ":" + career.Value + ":" + eventId.Value + ":" + car);
                return Task.FromResult(Result(requestId));
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var eventId = new EventId("event-frozen");
        var intent = new FrozenWeekendIntent(Career, eventId, "car-frozen", 11);
        var closeIntent = new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint");

        Assert.True(controller.CloseAndStartWeekend(closeIntent, intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, calls.Count);
        Assert.StartsWith("close:", calls[0], StringComparison.Ordinal);
        var closeRequestId = calls[0]["close:".Length..];
        var dispatch = calls[1].Split(':');
        Assert.Equal("dispatch", dispatch[0]);
        Assert.NotEqual(closeRequestId, dispatch[1]);
        Assert.Equal("controller-career", dispatch[2]);
        Assert.Equal("event-frozen", dispatch[3]);
        Assert.Equal("car-frozen", dispatch[4]);
        Assert.Equal(CareerOperationStatus.Succeeded, controller.State.Outcome);
    }

    [Fact]
    public async Task High_level_close_and_start_is_a_pausable_dispatch_operation()
    {
        var workspace = Result(Guid.Empty).Workspace;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) => Task.FromResult(Result(requestId)),
            async (requestId, _, _, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Result(requestId);
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var intent = new FrozenWeekendIntent(Career, new EventId("event-frozen"), "car-frozen");
        var closeIntent = new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint");

        Assert.True(controller.CloseAndStartWeekend(closeIntent, intent));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("dispatch:", controller.State.Operation, StringComparison.Ordinal);

        await controller.PauseObservationAsync(Career).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public async Task High_level_start_retry_after_dispatch_exception_reuses_the_same_request_id()
    {
        var workspace = Result(Guid.Empty).Workspace;
        var dispatchIds = new List<Guid>();
        var dispatchCalls = 0;
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) => Task.FromResult(Result(requestId)),
            (requestId, career, _, _, _) =>
            {
                dispatchCalls++;
                dispatchIds.Add(requestId);
                return dispatchCalls == 1
                    ? Task.FromException<CareerOperationResult>(new IOException("lost dispatch reply"))
                    : Task.FromResult(Result(requestId));
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var intent = new FrozenWeekendIntent(Career, new EventId("event-frozen"), "car-frozen");

        Assert.True(controller.StartWeekend(intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.StartWeekend(intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, dispatchIds.Count);
        Assert.Equal(dispatchIds[0], dispatchIds[1]);
        Assert.Equal(CareerOperationStatus.Succeeded, controller.State.Outcome);
    }

    [Fact]
    public async Task High_level_start_reuses_uncertain_dispatch_instead_of_closing_a_new_attempt()
    {
        var workspace = ActiveWorkspace();
        var closeCalls = 0;
        var dispatchCalls = 0;
        var dispatchIds = new List<Guid>();
        var frozenClose = new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint");
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("close", frozenClose)),
            (requestId, _, _) => { closeCalls++; return Task.FromResult(Result(requestId)); },
            (requestId, _, _, _, _) =>
            {
                dispatchCalls++;
                dispatchIds.Add(requestId);
                return dispatchCalls == 1
                    ? Task.FromException<CareerOperationResult>(new IOException("uncertain dispatch"))
                    : Task.FromResult(Result(requestId));
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")
            { CanRestartWithoutSave = true }));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var eventId = new EventId("event-frozen");
        var first = new FrozenWeekendIntent(Career, eventId, "car-frozen", 11,
            ExpectedActiveCareerId: Career, ExpectedActiveAttemptId: Attempt);
        Assert.True(controller.StartWeekend(first));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var replacementAttempt = new AttemptId("replacement");
        var second = new FrozenWeekendIntent(Career, eventId, "car-frozen", 11,
            ExpectedActiveCareerId: Career, ExpectedActiveAttemptId: replacementAttempt);
        Assert.True(controller.StartWeekend(second));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, closeCalls);
        Assert.Equal(2, dispatchIds.Count);
        Assert.Equal(dispatchIds[0], dispatchIds[1]);

        // The migrated operation must have removed the old key's request id; returning to that
        // original intent starts a genuinely new operation.
        Assert.True(controller.StartWeekend(first));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, dispatchIds.Count);
        Assert.NotEqual(dispatchIds[0], dispatchIds[2]);
    }

    [Fact]
    public async Task Confirmed_observer_pause_retires_the_start_identity_instead_of_replaying_it()
    {
        var workspace = ActiveWorkspace();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchIds = new List<Guid>();
        var closeCalls = 0;
        var frozenClose = new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint");
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("close", frozenClose)),
            (requestId, _, _) => { closeCalls++; return Task.FromResult(Result(requestId)); },
            async (requestId, _, _, _, ct) =>
            {
                dispatchIds.Add(requestId);
                entered.TrySetResult();
                if (dispatchIds.Count == 1) await Task.Delay(Timeout.Infinite, ct);
                return Result(requestId);
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")
            { CanRestartWithoutSave = true }));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var intent = new FrozenWeekendIntent(Career, new EventId("event-frozen"), "car-frozen", 11,
            ExpectedActiveCareerId: Career, ExpectedActiveAttemptId: Attempt);

        Assert.True(controller.StartWeekend(intent));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await controller.PauseObservationAsync(Career).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.IsBusy);

        Assert.True(controller.StartWeekend(intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, dispatchIds.Count);
        Assert.NotEqual(dispatchIds[0], dispatchIds[1]);
        Assert.Equal(2, closeCalls);
    }

    [Fact]
    public async Task Close_only_retry_does_not_adopt_a_different_confirmation_fingerprint()
    {
        var workspace = ActiveWorkspace();
        var closeIds = new List<Guid>();
        var dispatchIds = new List<Guid>();
        var service = new CareerWeekendOperations(
            (_, _) => Task.FromResult(workspace),
            (_, _, _) => Task.FromResult(new CloseAttemptPreview("unused")),
            (requestId, _, _) =>
            {
                closeIds.Add(requestId);
                return closeIds.Count == 1
                    ? Task.FromException<CareerOperationResult>(new IOException("uncertain close"))
                    : Task.FromResult(Result(requestId));
            },
            (requestId, _, _, _, _) =>
            {
                dispatchIds.Add(requestId);
                return Task.FromResult(Result(requestId));
            },
            (career, _) => Task.FromResult(new CareerResumeState(career, Attempt, false, "resume")));
        await using var controller = new CareerSessionController(
            (id, _, _) => Task.FromResult(Result(id)),
            (id, _, _, _) => Task.FromResult(Result(id)),
            (_, _, _) => Task.FromResult(Result(Guid.Empty)),
            weekends: service);
        var intent = new FrozenWeekendIntent(Career, new EventId("event-frozen"), "car-frozen", 11,
            ExpectedActiveCareerId: Career, ExpectedActiveAttemptId: Attempt);

        Assert.True(controller.CloseAndStartWeekend(
            new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint-old"), intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.CloseAndStartWeekend(
            new CloseAttemptIntent(Career, Attempt, "run-frozen", "fingerprint-new"), intent));
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, closeIds.Count);
        Assert.NotEqual(closeIds[0], closeIds[1]);
        Assert.Single(dispatchIds);
    }

    private static CareerWorkspace ActiveWorkspace()
    {
        var eventId = new EventId("event-frozen");
        var summary = new CareerSummary(Career, LicenseGrade.R, 2.5m, false, false, 11, Attempt, eventId)
        {
            Entry = new("Test driver", 95, "Manual")
        };
        var eventView = new CareerEventView(eventId, "Monza", EventType.Single, LicenseGrade.R, 0, [], null, []);
        var execution = new CareerExecutionView(Attempt, "run-frozen", DateTime.UtcNow, true, "setup",
            null, null, null, null, "NativeBound", null, [], 123);
        var detail = new CareerDetail(summary, null, eventView, [], null, execution, [], [], [], [], [], [], [], [],
            new CareerLifecycleView("Unknown", "No lifecycle proof.", []),
            TestEventContent.Content.ResolveExecutionMapping(), []);
        var availability = TestContentSource.Instance.Resolve();
        return new(availability, [summary], Career, Career, detail, [eventView], CareerCapabilities.Current, []);
    }

    private static CareerSessionController Create(Func<Guid, CareerId, CancellationToken, Task<CareerOperationResult>> dispatch) =>
        new(dispatch, (id, _, _, _) => Task.FromResult(Result(id)), (_, _, _) => Task.FromResult(Result(Guid.Empty)));
    private static CareerOperationResult Result(Guid id, CareerOperationStatus status = CareerOperationStatus.Succeeded) =>
        new(status, "exact coordinator reason", id, Career, Attempt, null,
            new(TestContentSource.Instance.Resolve(), [], null, Career, null, [], CareerCapabilities.Current, []));
}
