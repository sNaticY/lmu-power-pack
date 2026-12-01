using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Career;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class SessionHandoffStateTests
{
    private static readonly CareerId Career = new("handoff-career");
    private static readonly AttemptId Attempt = new("handoff-attempt");
    private static LmuRun Weekend => new()
    {
        RunId = "weekend", NativeSessionId = 42, Status = LmuRunStatus.AwaitingResult,
        Request = new("season", "track", "car", "GT3", [], 10, 90, 1,
            [new(SessionKind.Qualifying, TimeSpan.FromMinutes(10)), new(SessionKind.Race, TimeSpan.FromMinutes(20))])
    };
    private static LmuRun Partial => Weekend with { Sessions = [Result(SessionKind.Qualifying)] };

    [Fact]
    public void Game_loading_switches_the_mask_before_monitor_confirmation_and_clears_on_failure()
    {
        var state = new SessionHandoffState();
        Assert.False(state.ObserveGameLoading());
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
        Assert.True(state.ObserveGameLoading());
        Assert.True(state.GameLoading);
        Assert.Equal(SessionLaunchSource.ContinueFormal, state.Pending);
        Assert.Null(state.Loaded);
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(Partial));
        Assert.False(state.Ready(Weekend, SessionLaunchSource.ContinueFormal));
        Assert.True(state.Ready(Weekend, SessionLaunchSource.ContinueFormal, confirmedContinue: true));
        Assert.False(state.GameLoading);
        Assert.NotNull(state.Loaded);

        Assert.True(state.Abandon());
        Assert.True(state.Begin(SessionLaunchSource.Practice, null));
        Assert.True(state.ObserveGameLoading());
        state.FinishLoading(SessionLaunchSource.Practice);
        Assert.False(state.GameLoading);
        Assert.Null(state.Pending);
        Assert.Null(state.Loaded);
    }

    [Fact]
    public void Only_an_explicit_launch_can_open_the_mask_and_empty_checks_cannot_close_it()
    {
        var state = new SessionHandoffState();
        Assert.False(state.Ready(Weekend, SessionLaunchSource.Formal));
        Assert.True(state.Begin(SessionLaunchSource.Formal, "previous-weekend"));
        Assert.False(state.Ready(Weekend with { RunId = "previous-weekend" }, SessionLaunchSource.Formal));
        Assert.False(state.Ready(Weekend with { Status = LmuRunStatus.SettingUp }, SessionLaunchSource.Formal));
        Assert.True(state.Ready(Weekend, SessionLaunchSource.Formal));
        state.FinishLoading(SessionLaunchSource.Formal);
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(Weekend));
        Assert.NotNull(state.Loaded);
        Assert.False(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
    }

    [Fact]
    public void A_matched_save_opens_a_notice_and_continuing_requires_dismissing_it()
    {
        var state = Open();
        var save = new CareerResumeState(Career, Attempt, true, "Matched by frozen execution identity")
        { MatchedSave = new(new("race"), SessionKind.Race, DateTimeOffset.UtcNow, null, null, null, null, null, null) };
        Assert.Equal(SessionCheckOutcome.SavedProgress, state.CompleteCheck(Weekend, Career, Attempt, save));
        Assert.Equal(save.MatchedSave, state.Notice?.Save);
        Assert.Null(state.Loaded);
        Assert.False(state.Ready(Weekend, SessionLaunchSource.Formal), "A queued update must not reopen the mask.");
        Assert.False(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
        state.DismissNotice();
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
        var restored = Weekend with { Status = LmuRunStatus.Interrupted };
        Assert.False(state.Ready(restored, SessionLaunchSource.ContinueFormal));
        Assert.True(state.Ready(restored, SessionLaunchSource.ContinueFormal, confirmedContinue: true));
        Assert.Equal(SessionCheckOutcome.SavedProgress, state.CompleteCheck(Partial, Career, Attempt, save));
        Assert.NotNull(state.Notice);
    }

    [Fact]
    public void Partial_or_other_weekend_results_and_unrelated_saves_do_not_close_the_mask()
    {
        var state = Open();
        var partial = Weekend with { Status = LmuRunStatus.EvidenceCaptured, Sessions = [Result(SessionKind.Qualifying)] };
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(partial));
        var unrelated = new CareerResumeState(Career, new AttemptId("other-attempt"), true, "Other attempt");
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(partial, Career, Attempt, unrelated));
        var complete = Weekend with { Status = LmuRunStatus.EvidenceCaptured,
            Sessions = [Result(SessionKind.Qualifying), Result(SessionKind.Race)] };
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(complete with { RunId = "another-weekend" }));
        Assert.NotNull(state.Loaded);
        Assert.Equal(SessionCheckOutcome.CompleteResults, state.CompleteCheck(complete));
        Assert.Equal(2, state.Notice!.Results.Length);
        Assert.Null(state.Loaded);
    }

    [Fact]
    public void Save_exit_with_all_xml_files_prompts_for_saved_progress()
    {
        var state = Open();
        var race = Result(SessionKind.Race) with { Result = new(17, true, 0, []) };
        var results = Weekend with { Status = LmuRunStatus.PendingReview, Sessions = [Result(SessionKind.Qualifying), race] };
        var save = new CareerResumeState(Career, Attempt, true, "Matched save")
        { MatchedSave = new(new("race"), SessionKind.Race, DateTimeOffset.UtcNow, null, 17, 17, 1, null, null) };

        Assert.Equal(SessionCheckOutcome.SavedProgress, state.CompleteCheck(results, Career, Attempt, save));
        Assert.Equal(save.MatchedSave, state.Notice?.Save);
        Assert.False(state.CanAutomaticallySettle);
    }

    [Fact]
    public void A_reported_dnf_gets_a_notice_even_when_the_other_session_has_no_result()
    {
        var state = Open();
        var qualifying = Result(SessionKind.Qualifying) with { Result = new(17, true, 0, []) };
        var run = Weekend with { Status = LmuRunStatus.Interrupted, Sessions = [qualifying] };

        Assert.Equal(SessionCheckOutcome.DnfReported, state.CompleteCheck(run, Career, Attempt));
        var reported = Assert.Single(state.Notice!.Results);
        Assert.Equal("DNF", reported.FinishStatus);
        Assert.Equal(17, reported.ClassPosition);
        Assert.Null(state.Loaded);
        Assert.False(state.CanAutomaticallySettle);
    }

    [Theory]
    [InlineData(SessionLaunchSource.Formal, false)]
    [InlineData(SessionLaunchSource.ContinueFormal, false)]
    [InlineData(SessionLaunchSource.ContinueFormal, true)]
    public void Complete_results_trigger_auto_settlement_only_from_the_loaded_weekend(
        SessionLaunchSource source, bool storedCheck)
    {
        var state = new SessionHandoffState();
        if (storedCheck) Assert.True(state.OpenStoredWeekendCheck(Weekend));
        else
        {
            Assert.True(state.Begin(source, null));
            Assert.True(state.Ready(Weekend, source, confirmedContinue: true));
        }

        var complete = Weekend with { Status = LmuRunStatus.EvidenceCaptured,
            Sessions = [Result(SessionKind.Qualifying), Result(SessionKind.Race)] };
        Assert.False(state.CanAutomaticallySettle);
        Assert.Equal(SessionCheckOutcome.CompleteResults, state.CompleteCheck(complete, Career, Attempt));
        Assert.Equal(!storedCheck, state.CanAutomaticallySettle);
    }

    [Fact]
    public void A_continued_weekend_cannot_use_the_old_dnf_to_exit_a_check()
    {
        var state = new SessionHandoffState();
        var race = Result(SessionKind.Race) with { Result = new(17, true, 0, []) };
        var recorded = Weekend with { Status = LmuRunStatus.PendingReview, Sessions = [Result(SessionKind.Qualifying), race] };
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, recorded.RunId));
        Assert.True(state.Ready(recorded, SessionLaunchSource.ContinueFormal, confirmedContinue: true));

        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(recorded));
        Assert.NotNull(state.Loaded);
        Assert.Null(state.Notice);

        var newRace = race with { Evidence = race.Evidence! with { Sha256 = "new-result" } };
        Assert.Equal(SessionCheckOutcome.DnfReported, state.CompleteCheck(recorded with { Sessions = [Result(SessionKind.Qualifying), newRace] }));
        Assert.Equal(SessionCheckOutcome.DnfReported, state.Notice?.Outcome);
    }

    [Fact]
    public void Results_check_after_restart_uses_durable_evidence_and_waits_for_a_missing_continuation()
    {
        var state = new SessionHandoffState();
        var race = Result(SessionKind.Race) with { Result = new(17, true, 0, []) };
        var run = Weekend with { Status = LmuRunStatus.PendingReview, Sessions = [Result(SessionKind.Qualifying), race] };
        var execution = new CareerExecutionView(Attempt, run.RunId, run.CreatedAtUtc, true, "setup", null, null,
            null, null, "PendingReview", null, [], run.NativeSessionId) { RequiresResumeEvidence = true };
        Assert.True(state.OpenStoredWeekendCheck(run));

        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(run, Career, Attempt, execution: execution));
        Assert.NotNull(state.Loaded);
        Assert.Null(state.Notice);

        var recorded = execution with { RequiresResumeEvidence = false };
        Assert.Equal(SessionCheckOutcome.DnfReported, state.CompleteCheck(run, Career, Attempt, execution: recorded));
        Assert.Equal(SessionCheckOutcome.DnfReported, state.Notice?.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Continued_weekend_with_previous_dnf_keeps_waiting_after_the_loading_operation(bool confirmed)
    {
        var state = new SessionHandoffState();
        var weekend = Weekend with { Status = LmuRunStatus.PendingReview };
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, weekend.RunId));
        Assert.False(state.Ready(weekend, SessionLaunchSource.ContinueFormal));
        Assert.True(state.ObserveGameLoading());
        Assert.False(state.Ready(weekend, SessionLaunchSource.ContinueFormal));
        Assert.True(state.Ready(weekend, SessionLaunchSource.ContinueFormal, confirmedContinue: confirmed,
            continueConfirmationEnded: true));
        state.FinishLoading(SessionLaunchSource.ContinueFormal);
        Assert.False(state.Ready(weekend, SessionLaunchSource.Formal));
        Assert.Equal(weekend, state.Loaded);
        Assert.Equal(!confirmed, state.ContinueNeedsVerification);
    }

    [Fact]
    public void Partial_results_with_the_existing_checkpoint_can_close_a_continued_session()
    {
        var state = new SessionHandoffState();
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
        Assert.True(state.Ready(Weekend, SessionLaunchSource.ContinueFormal, confirmedContinue: true));
        var old = new CareerResumeState(Career, Attempt, true, "Matched save")
        {
            MatchedSaveSha256 = "loaded-sha",
            MatchedSave = new(new("race"), SessionKind.Race, DateTimeOffset.UtcNow, null, null, null, null, null, null)
        };
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(Weekend, Career, Attempt, old with { AttemptId = new("other") }));
        Assert.NotNull(state.Loaded);
        Assert.Equal(SessionCheckOutcome.SavedProgress, state.CompleteCheck(Partial, Career, Attempt, old));
        Assert.Null(state.Loaded);
    }

    [Fact]
    public void Explicit_abandon_closes_the_wait_without_reopening_from_notifications_or_changing_results()
    {
        var state = Open();
        var recorded = Partial;
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(recorded));
        Assert.True(state.Abandon());
        Assert.Null(state.Loaded);
        Assert.Single(recorded.Sessions);
        Assert.False(state.Ready(recorded, SessionLaunchSource.Formal));
        Assert.False(state.Abandon());
        Assert.True(state.Begin(SessionLaunchSource.ContinueFormal, Weekend.RunId));
        Assert.True(state.Ready(Weekend, SessionLaunchSource.ContinueFormal, confirmedContinue: true));
    }

    [Fact]
    public void Practice_requires_its_own_result_and_never_uses_a_formal_career_save()
    {
        var practice = Weekend with { Request = Weekend.Request with { Sessions = [new(SessionKind.Practice, TimeSpan.FromMinutes(10))] } };
        var state = new SessionHandoffState();
        Assert.True(state.Begin(SessionLaunchSource.Practice, null));
        Assert.True(state.Ready(practice, SessionLaunchSource.Practice));
        Assert.Equal(SessionCheckOutcome.NothingFound, state.CompleteCheck(practice, Career, Attempt,
            new CareerResumeState(Career, Attempt, true, "Formal save")));
        var result = Result(SessionKind.Practice) with { Evidence = null,
            StandaloneEvidence = new("practice.xml", 100, DateTime.UtcNow, "sha", "version", "P1", DateTime.UtcNow, 42) };
        Assert.Equal(SessionCheckOutcome.CompleteResults, state.CompleteCheck(practice with
            { Status = LmuRunStatus.EvidenceCaptured, Sessions = [result] }));
        Assert.Equal(SessionLaunchSource.Practice, state.Notice?.Source);
    }

    private static SessionHandoffState Open()
    {
        var state = new SessionHandoffState();
        Assert.True(state.Begin(SessionLaunchSource.Formal, null));
        Assert.True(state.Ready(Weekend, SessionLaunchSource.Formal));
        return state;
    }

    private static LmuRunSession Result(SessionKind kind) => new()
    {
        Kind = kind, Status = LmuRunSessionStatus.Collected,
        Result = new(1, false, 0, []),
        Evidence = new("archived.xml", "result.xml", "sha", 100, DateTime.UtcNow, 42)
    };
}
