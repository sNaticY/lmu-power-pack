using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Tests.Lmu.Availability;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

/// <summary>
/// Production-path series checks: one attempt across rounds, per-round bindings/sessions/receipts,
/// between-round reload, wrong-round rejection, zero-point DNF progression and final-only overall
/// points stars. Offline only; no LMU process is started.
/// </summary>
public sealed class SeriesSettlementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "series-settlement", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task A_missing_later_venue_blocks_new_series_before_an_attempt_is_created()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var responses = AvailabilityResponses();
        var tracks = System.Text.Json.Nodes.JsonNode.Parse(
            responses[LmuAvailabilityEndpoints.TracksInSeries].Body)!.AsArray();
        tracks[1]!["isOwned"] = false;
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200, tracks.ToJsonString());
        var availability = new LmuAvailabilityService(new ScriptedAvailabilityHttp(responses));
        var contentPath = Path.Combine(_root, "content", "series.json");
        Directory.CreateDirectory(Path.GetDirectoryName(contentPath)!);
        File.WriteAllText(contentPath, System.Text.Json.JsonSerializer.Serialize(
            SeriesSettlementFixture.Pack(fixture.SaveRoot), CareerContentStore.JsonOptions));
        var coordinator = new OfficialCareerCoordinator(fixture.Store,
            new CareerContentStore(contentPath), availability,
            fixture.Runs, new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest);

        var result = await coordinator.EnrollAsync(Guid.NewGuid(),
            SeriesSettlementFixture.Career, SeriesSettlementFixture.CarIds[0]);

        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Contains("every round's track", result.Reason, StringComparison.Ordinal);
        var after = await fixture.LoadAsync();
        Assert.Null(after.Career.ActiveAttempt);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.SeriesPlan);
    }

    [Fact]
    public async Task Failed_round_start_is_discarded_without_losing_settled_series_rounds()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        var before = await fixture.LoadAsync();
        var failed = await fixture.BindRoundAsync(1);
        await SeriesCoordinator(fixture).DiscardFailedStartsAsync();
        var recovered = await fixture.LoadAsync();
        Assert.Null(recovered.ActiveBinding);
        Assert.Null(recovered.ActiveExecution);
        Assert.Equal(before.Career.ActiveAttempt, recovered.Career.ActiveAttempt);
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.Verified!.Receipts),
            OfficialCareerStore.PayloadFingerprint(recovered.Verified!.Receipts));
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.Safety), OfficialCareerStore.PayloadFingerprint(recovered.Safety));
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(before.SafetyLedger), OfficialCareerStore.PayloadFingerprint(recovered.SafetyLedger));
        Assert.Equal(before.Career.ClaimedGoals, recovered.Career.ClaimedGoals);
        Assert.Null(recovered.SeriesPlan!.Rounds[1].BoundAtUtc);
        var decision = await new CareerWeekendOperations(SeriesCoordinator(fixture)).PrepareStartAsync(
            new(SeriesSettlementFixture.Career, SeriesSettlementFixture.Event, SeriesSettlementFixture.CarIds[0]));
        Assert.Equal(WeekendStartDecisionKind.Ready, decision.Kind);
        var retry = await fixture.BindRoundAsync(1);
        Assert.Equal(failed.AttemptId, retry.AttemptId);
        Assert.NotEqual(failed.Sessions[0].SessionId, retry.Sessions[0].SessionId);
        await fixture.SettleRoundAsync();
        Assert.Equal(2, (await fixture.LoadAsync()).Career.ActiveAttempt!.NextStageIndex);
    }

    [Fact]
    public async Task Between_round_plan_with_default_participant_count_survives_store_round_trip()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        var store = new OfficialCareerStore(_root);
        var before = (await store.LoadAsync(SeriesSettlementFixture.Career))!;
        var plan = before.SeriesPlan!;
        var round = plan.Rounds[1];
        plan = plan.BindRound(1, round with { Execution = round.Execution with { ParticipantCountExpectation = 0 } });
        await store.MutateAsync(before.Career.Id, before.Revision, (current, _) =>
            (current with { SeriesPlan = plan, Revision = current.Revision + 1 }, true), default);
        var reloaded = (await new OfficialCareerStore(_root).LoadAsync(before.Career.Id))!;
        Assert.Equal(0, reloaded.SeriesPlan!.Rounds[1].Execution.ParticipantCountExpectation);
        Assert.Equal(1, reloaded.Career.ActiveAttempt!.NextStageIndex);
        Assert.Null(reloaded.ActiveBinding);
    }

    [Fact]
    public async Task Three_rounds_keep_one_attempt_fresh_sessions_and_award_overall_stars_only_after_the_final_round()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var attemptId = (await fixture.BindRoundAsync(0)).AttemptId;
        var firstQualifying = fixture.QualifyingSession;
        var firstRace = fixture.RaceSession;
        Assert.Equal(0, (await fixture.LoadAsync()).Career.ActiveAttempt!.NextStageIndex);

        await fixture.SettleRoundAsync();
        var afterRound1 = await fixture.LoadAsync();
        Assert.Equal(attemptId, afterRound1.Career.ActiveAttempt!.Id);
        Assert.Equal(1, afterRound1.Career.ActiveAttempt.NextStageIndex);
        Assert.Null(afterRound1.ActiveBinding);
        Assert.Null(afterRound1.ActiveExecution);
        Assert.False(afterRound1.Career.Results.ContainsKey(SeriesSettlementFixture.Event));
        var round1Audit = Assert.Single(afterRound1.Verified!.CompletedAttempts);
        Assert.Equal(SeriesSettlementFixture.Stages[0], round1Audit.StageId);
        var round1Receipt = Assert.Single(afterRound1.Verified.Receipts.Where(r => r.Kind == SessionKind.Race));
        Assert.Equal(25, round1Receipt.ChampionshipPoints);
        Assert.DoesNotContain("series-overall-points", round1Receipt.GoalsMet.Select(id => id.Value));

        // Between-round state survives an independent store instance (process restart).
        var reloaded = await new OfficialCareerStore(_root).LoadAsync(SeriesSettlementFixture.Career);
        Assert.NotNull(reloaded);
        Assert.Equal(1, reloaded!.Career.ActiveAttempt!.NextStageIndex);
        Assert.NotNull(reloaded.SeriesPlan);
        Assert.Null(reloaded.ActiveBinding);

        // Round two binds the same attempt with different SessionIds and its own stage.
        await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            fixture.BindRoundAsync(1, SeriesSettlementFixture.CarIds[1]));
        var second = await fixture.BindRoundAsync(1);
        Assert.Equal(attemptId, second.AttemptId);
        Assert.Equal(SeriesSettlementFixture.Stages[1], second.StageId);
        Assert.NotEqual(firstQualifying, fixture.QualifyingSession);
        Assert.NotEqual(firstRace, fixture.RaceSession);
        Assert.Null(reloaded.SeriesPlan!.RoundAt(1)!.SelectedCarAssetId);
        Assert.Equal(SeriesSettlementFixture.CarIds[0], second.Content.Ownership.Cars.Single());
        Assert.Equal(SeriesSettlementFixture.Stages[1], second.Content.Stages[1].Id);
        Assert.Equal(SeriesSettlementFixture.TrackIds[1], second.Content.Ownership.Tracks.Single());

        await fixture.SettleRoundAsync();
        var afterRound2 = await fixture.LoadAsync();
        Assert.Equal(2, afterRound2.Career.ActiveAttempt!.NextStageIndex);
        var round2Receipt = afterRound2.Verified!.Receipts.Single(r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[1]);
        Assert.Equal(25, round2Receipt.ChampionshipPoints);
        Assert.DoesNotContain("series-overall-points", round2Receipt.GoalsMet.Select(id => id.Value));

        await fixture.BindRoundAsync(2);
        await fixture.SettleRoundAsync();
        var completed = await fixture.LoadAsync();
        Assert.Null(completed.Career.ActiveAttempt);
        Assert.Null(completed.ActiveBinding);
        Assert.Null(completed.SeriesPlan);
        Assert.Equal(ResultState.EditionCompleted,
            completed.Career.Results[SeriesSettlementFixture.Event]);
        Assert.Equal(3, completed.Verified!.CompletedAttempts.Length);
        Assert.All(completed.Verified.CompletedAttempts, audit => Assert.Equal(attemptId, audit.AttemptId));

        var finalReceipt = completed.Verified.Receipts.Single(r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[2]);
        Assert.Equal(25, finalReceipt.ChampionshipPoints);
        Assert.Contains("series-overall-points", finalReceipt.GoalsMet.Select(id => id.Value));
        Assert.Contains("series-r3-finish", finalReceipt.GoalsMet.Select(id => id.Value));
        Assert.Contains("series-r3-podium", finalReceipt.GoalsMet.Select(id => id.Value));
        Assert.Contains(new StableGoalId("series-overall-points"), completed.Career.ClaimedGoals);
        Assert.Equal(5, completed.Career.ClaimedGoals.Count);
        Assert.Equal(75, (await new OfficialCareerStore(_root).LoadAsync(SeriesSettlementFixture.Career))!
            .Verified!.Receipts.Where(r => r.Kind == SessionKind.Race).Sum(r => r.ChampionshipPoints!.Value));
    }

    [Fact]
    public async Task A_dnf_scores_zero_and_still_advances_to_the_next_round()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        SeriesSettlementFixture.ConfigureRace(0, "DNF", 0);
        await fixture.SettleRoundAsync(expectDnf: true);
        var snapshot = await fixture.LoadAsync();
        Assert.Equal(1, snapshot.Career.ActiveAttempt!.NextStageIndex);
        var receipt = snapshot.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        Assert.Equal(0, receipt.ChampionshipPoints);
        Assert.Equal(ResultState.Dnf, receipt.Result);
        Assert.Empty(receipt.GoalsMet);
        Assert.Equal(ResultState.Dnf, snapshot.Career.Stages[SeriesSettlementFixture.Stages[0]].Result);
    }

    [Fact]
    public async Task A_previous_round_result_is_not_accepted_for_the_current_round()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        var previousRace = fixture.RaceSession;
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(1);
        var snapshot = await fixture.LoadAsync();
        var wrong = await fixture.Settlement.SettleAsync(SeriesSettlementFixture.Career,
            snapshot.ActiveBinding!.AttemptId, previousRace, Guid.NewGuid(), snapshot.Revision);
        Assert.Equal(OfficialSettlementStatus.Blocked, wrong.Status);
        Assert.Contains("receipt already exists", wrong.Reason, StringComparison.OrdinalIgnoreCase);

        var foreignSession = new SessionId(Guid.NewGuid().ToString("N"));
        var foreign = await fixture.Settlement.SettleAsync(SeriesSettlementFixture.Career,
            snapshot.ActiveBinding.AttemptId, foreignSession, Guid.NewGuid(), snapshot.Revision);
        Assert.Equal(OfficialSettlementStatus.Blocked, foreign.Status);
        Assert.Contains("frozen execution", foreign.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_series_view_reports_the_current_round_and_verified_points()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var coordinator = new OfficialCareerCoordinator(
            fixture.Store, TestContentSource.Instance, new UnusedAvailability(),
            fixture.Runs,
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest);
        var workspace = await coordinator.LoadAsync(SeriesSettlementFixture.Career);
        Assert.Null(workspace.Selected!.Series);

        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        workspace = await coordinator.LoadAsync(SeriesSettlementFixture.Career);
        var series = workspace.Selected!.Series;
        Assert.NotNull(series);
        Assert.Equal(2, series!.RoundIndex);
        Assert.Equal(3, series.RoundCount);
        Assert.Equal(25, series.Points);
        Assert.Equal(SeriesSettlementFixture.Stages[1], series.StageId);
        Assert.Equal("Round 2", series.RoundTitle);
        Assert.Equal("Venue B", series.Venue);
        Assert.Equal(2, workspace.Selected.Summary.Series!.RoundIndex);
    }

    [Fact]
    public async Task The_coordinator_binds_each_series_round_without_entering_a_new_attempt()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var availability = new LmuAvailabilityService(new ScriptedAvailabilityHttp(AvailabilityResponses()));
        var authored = SeriesSettlementFixture.Pack(fixture.SaveRoot).Events[0]
            .Build("series-test-v1", SeriesSettlementFixture.RulesVersion);
        var coordinator = new OfficialCareerCoordinator(fixture.Store, new SeriesContentSource(authored), availability,
            fixture.Runs,
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest);

        var first = await coordinator.EnrollAsync(Guid.NewGuid(), SeriesSettlementFixture.Career,
            SeriesSettlementFixture.CarIds[0]);
        Assert.True(first.IsSuccess, first.Reason);
        var attemptId = first.AttemptId!.Value;
        var firstBinding = Assert.IsType<CareerDetail>(first.Workspace.Selected).Binding!;
        Assert.Equal(SeriesSettlementFixture.Stages[0], firstBinding.StageId);
        Assert.Equal(1, first.Workspace.Selected!.Series!.RoundIndex);
        await fixture.AlignBindingClockAsync();

        await fixture.SettleRoundAsync();
        var switched = await coordinator.EnrollAsync(Guid.NewGuid(), SeriesSettlementFixture.Career,
            SeriesSettlementFixture.CarIds[1]);
        Assert.Equal(CareerOperationStatus.Blocked, switched.Status);
        Assert.Contains("locked", switched.Reason, StringComparison.OrdinalIgnoreCase);
        var second = await coordinator.EnrollAsync(Guid.NewGuid(), SeriesSettlementFixture.Career,
            SeriesSettlementFixture.CarIds[0]);
        Assert.True(second.IsSuccess, second.Reason);
        Assert.Equal(attemptId, second.AttemptId);
        await fixture.AlignBindingClockAsync();
        var secondBinding = (await fixture.LoadAsync()).ActiveBinding!;
        Assert.Equal(SeriesSettlementFixture.Stages[1], secondBinding.StageId);
        Assert.Equal(SeriesSettlementFixture.CarIds[0], secondBinding.Content.Ownership.Cars.Single());
        Assert.NotEqual(firstBinding.Sessions[0].SessionId, secondBinding.Sessions[0].SessionId);
        var snapshot = await fixture.LoadAsync();
        Assert.Equal(attemptId, snapshot.Career.ActiveAttempt!.Id);
        Assert.Equal(1, snapshot.Career.ActiveAttempt.NextStageIndex);
        Assert.Equal(2, snapshot.Verified!.Admissions!.Value.Count(a => a.Purpose == "Enrollment"));
    }

    [Fact]
    public async Task Replaying_the_final_settlement_does_not_award_the_overall_goal_twice()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        for (var round = 0; round < 3; round++)
        {
            await fixture.BindRoundAsync(round);
            await fixture.SettleRoundAsync();
        }
        var completed = await fixture.LoadAsync();
        var receipt = completed.Verified!.Receipts.Single(r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[2]);
        var replay = await fixture.Settlement.SettleAsync(SeriesSettlementFixture.Career,
            receipt.AttemptId, receipt.SessionId, receipt.RequestId, (await fixture.LoadAsync()).Revision);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        var again = await fixture.LoadAsync();
        Assert.Equal(5, again.Career.ClaimedGoals.Count);
        Assert.Equal(3, again.Verified!.Receipts.Count(r => r.Kind == SessionKind.Race));
        Assert.Equal(6, again.Verified.Receipts.Length);
    }

    [Fact]
    public async Task A_final_round_dnf_keeps_the_accumulated_points_star_and_awards_no_round_goal()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(1);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(2);
        SeriesSettlementFixture.ConfigureRace(2, "DNF", 0);
        await fixture.SettleRoundAsync(expectDnf: true);
        var completed = await fixture.LoadAsync();
        Assert.Equal(ResultState.EditionCompleted,
            completed.Career.Results[SeriesSettlementFixture.Event]);
        var receipt = completed.Verified!.Receipts.Single(r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[2]);
        Assert.False(receipt.RaceFinished);
        Assert.True(receipt.HasFinalDnf);
        Assert.Equal(0, receipt.ChampionshipPoints);
        var met = receipt.GoalsMet.Select(id => id.Value).ToArray();
        Assert.Contains("series-overall-points", met);
        Assert.DoesNotContain("series-r3-finish", met);
        Assert.DoesNotContain("series-r3-podium", met);
    }

    [Fact]
    public async Task Production_begin_weekend_admissions_cover_same_car_three_rounds_and_final_reload()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var contentPath = Path.Combine(_root, "content", "series.json");
        Directory.CreateDirectory(Path.GetDirectoryName(contentPath)!);
        var pack = SeriesSettlementFixture.Pack(fixture.SaveRoot);
        File.WriteAllText(contentPath, System.Text.Json.JsonSerializer.Serialize(pack, CareerContentStore.JsonOptions));
        var contentStore = new CareerContentStore(contentPath);
        contentStore.SaveDraft(pack, new HashSet<EventId>());
        var availability = new LmuAvailabilityService(new ScriptedAvailabilityHttp(AvailabilityResponses()));
        var coordinator = new OfficialCareerCoordinator(fixture.Store, contentStore, availability,
            fixture.RunsAt(() => DateTime.UtcNow),
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest);

        AttemptId? attemptId = null;
        for (var round = 0; round < 3; round++)
        {
            var begin = await coordinator.BeginWeekendAsync(Guid.NewGuid(),
                SeriesSettlementFixture.Career, SeriesSettlementFixture.Event,
                SeriesSettlementFixture.CarIds[0]);
            Assert.True(begin.IsSuccess, begin.Reason);
            attemptId ??= begin.AttemptId;
            Assert.Equal(attemptId, begin.AttemptId);
            var dispatched = await fixture.LoadAsync();
            Assert.Equal(SeriesSettlementFixture.Stages[round], dispatched.ActiveBinding!.StageId);
            var seriesView = begin.Workspace.Selected!.Series;
            Assert.NotNull(seriesView);
            Assert.Equal(SeriesSettlementFixture.CarIds[0], seriesView!.LockedCarAssetId);
            Assert.Equal(SeriesSettlementFixture.TrackIds[round],
                seriesView.Dispatch!.ReviewedMapping.TrackAssetId);
            Assert.Equal(SeriesSettlementFixture.TrackIds[round], seriesView.Execution.TrackAssetId);
            Assert.True(seriesView.TryForCar(SeriesSettlementFixture.CarIds[0], out var frozen));
            Assert.Equal(SeriesSettlementFixture.TrackIds[round], frozen.TrackAssetId);
            Assert.False(seriesView.TryForCar(SeriesSettlementFixture.CarIds[1], out _));
            var admission = dispatched.Verified!.Admissions!.Value.Last(a => a.Purpose == "Enrollment");
            Assert.Equal(SeriesSettlementFixture.Stages[round], admission.StageId);
            Assert.Equal(SeriesSettlementFixture.CarIds[0], admission.CarAssetId);
            Assert.Equal(SeriesSettlementFixture.TrackIds[round], admission.TrackAssetId);
            Assert.Equal(SeriesSettlementFixture.TrackIds[round],
                dispatched.ActiveExecution!.Setup.TrackAssetId);
            await fixture.SettleRoundAsync(startRun: false);
        }

        var completed = await fixture.LoadAsync();
        Assert.Equal(ResultState.EditionCompleted,
            completed.Career.Results[SeriesSettlementFixture.Event]);
        Assert.Null(completed.SeriesPlan);
        Assert.Equal(3, completed.Verified!.Receipts.Count(r => r.Kind == SessionKind.Race));
        Assert.All(completed.Verified.Receipts.Where(r => r.Kind == SessionKind.Race),
            r => Assert.Equal(25, r.ChampionshipPoints));

        // Final snapshot must validate after the plan is cleared: admissions rely on their archived
        // round bindings, not on the active plan.
        var reloaded = await new OfficialCareerStore(_root).LoadAllAsync();
        var career = Assert.Single(reloaded);
        var enrollments = career.Verified!.Admissions!.Value
            .Where(a => a.Purpose == "Enrollment").OrderBy(a => a.CapturedAtUtc).ToArray();
        Assert.Equal(3, enrollments.Length);
        Assert.Equal(SeriesSettlementFixture.Stages, enrollments.Select(a => a.StageId!.Value));
        Assert.All(enrollments, admission =>
        {
            Assert.Equal(SeriesSettlementFixture.CarIds[0], admission.CarAssetId);
            Assert.Equal(SeriesSettlementFixture.CarIds[0],
                career.Verified.CompletedAttempts.Single(a => a.StageId == admission.StageId)
                    .OriginalBinding.Content.Ownership.Cars.Single());
        });
        Assert.Equal(3, career.Verified.CompletedAttempts.Length);
    }

    [Fact]
    public async Task A_bound_series_round_can_be_closed_as_an_abandoned_edition()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(1);
        var snapshot = await fixture.LoadAsync();
        var coordinator = SeriesCoordinator(fixture);
        var preview = await coordinator.PreviewCloseAttemptAsync(SeriesSettlementFixture.Career,
            snapshot.Career.ActiveAttempt!.Id);
        Assert.NotNull(preview.Intent);
        var closed = await coordinator.CloseAttemptAsync(Guid.NewGuid(), preview.Intent!);
        Assert.True(closed.IsSuccess, closed.Reason);
        var after = await fixture.LoadAsync();
        Assert.Null(after.Career.ActiveAttempt);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.SeriesPlan);
        Assert.Equal(ResultState.EditionAbandoned,
            after.Career.Results[SeriesSettlementFixture.Event]);
        Assert.Single(after.Verified!.ClosedAttempts!.Value);
        Assert.Equal(SeriesSettlementFixture.Stages[1],
            after.Verified.ClosedAttempts.Value[0].StageId);
        Assert.Equal(25, after.Verified.Receipts.Where(r => r.Kind == SessionKind.Race)
            .Sum(r => r.ChampionshipPoints!.Value));
        Assert.Null(after.Verified.ClosedAttempts.Value[0].OriginalExecution);
    }

    [Fact]
    public async Task A_between_round_series_can_be_abandoned_and_keeps_its_settled_round()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        var snapshot = await fixture.LoadAsync();
        var coordinator = SeriesCoordinator(fixture);
        var preview = await coordinator.PreviewCloseAttemptAsync(SeriesSettlementFixture.Career,
            snapshot.Career.ActiveAttempt!.Id);
        Assert.NotNull(preview.Intent);
        var closed = await coordinator.CloseAttemptAsync(Guid.NewGuid(), preview.Intent!);
        Assert.True(closed.IsSuccess, closed.Reason);
        var after = await fixture.LoadAsync();
        Assert.Null(after.Career.ActiveAttempt);
        Assert.Null(after.SeriesPlan);
        Assert.Equal(ResultState.EditionAbandoned,
            after.Career.Results[SeriesSettlementFixture.Event]);
        Assert.Equal(ResultState.Finished, after.Career.Stages[SeriesSettlementFixture.Stages[0]].Result);
        var race = Assert.Single(after.Verified!.Receipts.Where(r => r.Kind == SessionKind.Race));
        Assert.Equal(25, race.ChampionshipPoints);
        Assert.Single(after.Verified.CompletedAttempts);
        Assert.Null(after.Verified.ClosedAttempts);
        Assert.Equal(25, after.Verified.Receipts.Where(r => r.Kind == SessionKind.Race)
            .Sum(r => r.ChampionshipPoints!.Value));
    }

    [Fact]
    public async Task A_final_round_qualifying_dnf_still_awards_accumulated_points_stars()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(1);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(2);
        SeriesSettlementFixture.ConfigureQualifyingDnf();
        await fixture.SettleRoundAsync(expectQualifyingDnf: true);

        var completed = await fixture.LoadAsync();
        Assert.Null(completed.Career.ActiveAttempt);
        Assert.Null(completed.SeriesPlan);
        Assert.Equal(ResultState.EditionCompleted,
            completed.Career.Results[SeriesSettlementFixture.Event]);
        Assert.DoesNotContain(completed.Verified!.Receipts, r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[2]);
        var qualifying = completed.Verified.Receipts.Single(r =>
            r.Kind == SessionKind.Qualifying && r.StageId == SeriesSettlementFixture.Stages[2]);
        Assert.Equal(ResultState.Dnf, qualifying.Result);
        Assert.Equal(0, qualifying.ChampionshipPoints);
        Assert.Contains("series-overall-points", qualifying.GoalsMet.Select(id => id.Value));
        var reloaded = await new OfficialCareerStore(_root).LoadAsync(SeriesSettlementFixture.Career);
        Assert.NotNull(reloaded);
        Assert.Contains("series-overall-points",
            reloaded!.Career.ClaimedGoals.Select(id => id.Value));
    }

    [Fact]
    public async Task A_single_event_with_overall_goals_still_settles_them()
    {
        var overall = new StableGoalId("single-overall");
        var definition = VerifiedSettlementFixture.Definition with
        {
            OverallGoals = [new GoalDefinition(overall, "Single overall", 1, GoalPredicate.Finished())]
        };
        using var fixture = await VerifiedSettlementFixture.CreateAsync(
            Path.Combine(_root, "single"), definition: definition);
        var end = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, end.Status);
        var qualifying = await fixture.SettleQualifyingAsync();
        Assert.True(qualifying.Status == OfficialSettlementStatus.Applied, qualifying.Reason);
        await fixture.AssessRaceFinalityAsync();
        var race = await fixture.SettleRaceAsync();
        Assert.True(race.Status == OfficialSettlementStatus.Applied, race.Reason);
        Assert.Contains(overall, race.GoalsMet);
        Assert.Equal(4, (await fixture.LoadAsync()).Career.ClaimedGoals.Count);
    }

    [Fact]
    public async Task Enrollment_without_a_resolved_series_mapping_leaves_no_attempt()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var availability = new LmuAvailabilityService(new ScriptedAvailabilityHttp(AvailabilityResponses()));
        var coordinator = new OfficialCareerCoordinator(fixture.Store,
            new SeriesContentSource(SeriesSettlementFixture.Content), availability,
            fixture.Runs,
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence));
        var result = await coordinator.EnrollAsync(Guid.NewGuid(), SeriesSettlementFixture.Career);
        Assert.Equal(CareerOperationStatus.Blocked, result.Status);
        Assert.Contains("No resolved machine dispatch", result.Reason, StringComparison.Ordinal);
        var snapshot = await fixture.LoadAsync();
        Assert.Null(snapshot.Career.ActiveAttempt);
        Assert.Null(snapshot.ActiveBinding);
        Assert.Null(snapshot.SeriesPlan);
    }

    [Fact]
    public async Task A_default_mapping_is_frozen_before_binding_and_survives_profile_changes()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        var content = SeriesSettlementFixture.SameTrackContent;
        var profile = new MutableProfileSource(DefaultProfile(fixture.SaveRoot));
        var availability = new LmuAvailabilityService(new ScriptedAvailabilityHttp(AvailabilityResponses()));
        var coordinator = new OfficialCareerCoordinator(fixture.Store,
            new SeriesContentSource(content), availability, fixture.RunsAt(() => DateTime.UtcNow),
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest, profile: profile);
        var enrolled = await coordinator.EnrollAsync(Guid.NewGuid(), SeriesSettlementFixture.Career,
            SeriesSettlementFixture.CarIds[0]);
        Assert.True(enrolled.IsSuccess, enrolled.Reason);
        var bound = await fixture.LoadAsync();
        Assert.All(bound.SeriesPlan!.Rounds, round => Assert.NotNull(round.Dispatch));
        var frozenFingerprint = bound.SeriesPlan.Fingerprint;

        // The profile source no longer provides a mapping; the bound round still dispatches from
        // the persisted plan only.
        profile.Current = null;
        var dispatched = await coordinator.BeginWeekendAsync(Guid.NewGuid(),
            SeriesSettlementFixture.Career);
        Assert.True(dispatched.IsSuccess, dispatched.Reason);
        var after = await fixture.LoadAsync();
        Assert.NotNull(after.ActiveExecution);
        Assert.Equal(frozenFingerprint, after.SeriesPlan!.Fingerprint);
        Assert.All(after.SeriesPlan.Rounds, round => Assert.NotNull(round.Dispatch));
    }

    [Fact]
    public async Task SettleAttempt_uses_a_persisted_qualifying_final_dnf_without_race_finality()
    {
        using var fixture = await SeriesSettlementFixture.CreateAsync(_root);
        await fixture.BindRoundAsync(0);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(1);
        await fixture.SettleRoundAsync();
        await fixture.BindRoundAsync(2);
        SeriesSettlementFixture.ConfigureQualifyingDnf();
        await fixture.StartRoundAsync();
        var decision = await fixture.DecideQualifyingFinalDnfAsync();
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var snapshot = await fixture.LoadAsync();
        Assert.Null(snapshot.Finality!.Finalities.SingleOrDefault());

        var coordinator = new OfficialCareerCoordinator(fixture.Store,
            new SeriesContentSource(SeriesSettlementFixture.Content), new UnusedAvailability(),
            fixture.Runs,
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest with { SettlementEnabled = true },
            finality: fixture.Finality, settlement: fixture.Settlement, activity: new IdleActivity());
        var result = await coordinator.SettleAttemptAsync(Guid.NewGuid(),
            SeriesSettlementFixture.Career, snapshot.ActiveBinding!.AttemptId);
        Assert.True(result.IsSuccess, result.Reason);
        var completed = await fixture.LoadAsync();
        Assert.Null(completed.Career.ActiveAttempt);
        Assert.Equal(ResultState.EditionCompleted,
            completed.Career.Results[SeriesSettlementFixture.Event]);
        Assert.DoesNotContain(completed.Verified!.Receipts, r =>
            r.Kind == SessionKind.Race && r.StageId == SeriesSettlementFixture.Stages[2]);
        var qualifying = completed.Verified.Receipts.Single(r =>
            r.Kind == SessionKind.Qualifying && r.StageId == SeriesSettlementFixture.Stages[2]);
        Assert.Equal(0, qualifying.ChampionshipPoints);
        Assert.Contains("series-overall-points", qualifying.GoalsMet.Select(id => id.Value));
        Assert.NotNull(await new OfficialCareerStore(_root).LoadAsync(SeriesSettlementFixture.Career));
    }

    private static DispatchProfile DefaultProfile(string saveRoot) => new(
        DispatchProfile.Version,
        new ReviewedMapping(SeriesSettlementFixture.TrackIds[0],
            SeriesSettlementFixture.CarIds[0], FactsTestData.TrackData, "SERIES_SCENE",
            SeriesSettlementFixture.CarIds[0] + ".VEH", "default test reviewed mapping"),
        saveRoot, "Player",
        [new(SessionKind.Qualifying, "SERIES_SCENE", "Series Car"),
         new(SessionKind.Race, "SERIES_SCENE", "Series Car")],
        ImmutableDictionary<string, LmuSessionPhase>.Empty);

    private sealed class MutableProfileSource(DispatchProfile? current)
        : IDispatchProfileSource
    {
        public DispatchProfile? Current { get; set; } = current;
        public string Reason => "test profile source";
    }

    private static OfficialCareerCoordinator SeriesCoordinator(SeriesSettlementFixture fixture) =>
        new(fixture.Store, new SeriesContentSource(SeriesSettlementFixture.Content), new UnusedAvailability(),
            fixture.Runs,
            new OfficialQualifyingEndService(fixture.Store, fixture.Evidence),
            CareerCapabilities.IsolatedTest, activity: new IdleActivity());

    private sealed class IdleActivity : LMUPowerPack.Lmu.ILmuAttemptActivity
    {
        public Task<LMUPowerPack.Lmu.LmuAttemptActivity> ObserveAsync(long? expectedNativeId,
            CancellationToken ct) =>
            Task.FromResult(new LMUPowerPack.Lmu.LmuAttemptActivity(false, false, "Idle in test."));
    }

    private static Dictionary<string, LmuReadOnlyResponse> AvailabilityResponses()
    {
        var tracks = new System.Text.Json.Nodes.JsonArray(SeriesSettlementFixture.TrackIds
            .Select((id, index) => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id,
                ["eventName"] = "Venue " + (char)('A' + index),
                ["properTrackName"] = "Venue " + (char)('A' + index),
                ["isOwned"] = true
            }).ToArray()).ToJsonString();
        var cars = new System.Text.Json.Nodes.JsonArray(SeriesSettlementFixture.CarIds
            .Select((id, index) => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id,
                ["desc"] = "Series Car " + (index + 1),
                ["fullPathTree"] = "2026, GT3, Series Car " + (index + 1),
                ["isOwned"] = true,
                ["vehFile"] = Path.Combine(Path.GetTempPath(), "opencode", "series-install", id + ".VEH")
            }).ToArray()).ToJsonString();
        return new()
        {
            [LmuAvailabilityEndpoints.CurrentSeason] = new(200, "\"wec2026\""),
            [LmuAvailabilityEndpoints.TracksInSeries] = new(200, tracks),
            [LmuAvailabilityEndpoints.AvailableVehicles] = new(200, cars)
        };
    }

    private sealed class SeriesContentSource(EventContent content) : IOfficialEventContentSource
    {
        public OfficialContentAvailability Resolve() => new(true, false, "series test content",
            new ContentCatalog([content.Definition]));
        public EventContent? Find(EventId id) => id == content.Definition.Id ? content : null;
        public EventContent? First => content;
    }

    private sealed class UnusedAvailability : ILmuAvailabilityVerifier
    {
        public Task<LmuAvailabilitySnapshot> VerifyEnrollmentAsync(
            LmuAvailabilityRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<LmuAvailabilitySnapshot> VerifyPreDispatchAsync(
            LmuAvailabilityRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
