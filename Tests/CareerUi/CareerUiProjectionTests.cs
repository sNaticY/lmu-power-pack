using System.Collections.Immutable;
using LMUPowerPack.App.Components;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class CareerUiProjectionTests
{
    private static readonly EventContent Content = TestEventContent.Content;

    [Fact]
    public void Career_total_uses_persisted_awards_while_the_selected_card_shows_current_goals()
    {
        CareerGoalView Goal(string id, int stars, bool claimed = true) => new(new(id), id, stars, null, claimed);
        var first = CreateEventView() with { Goals = [Goal("first", 4)] };
        var second = first with { EventId = new("second-event"), Goals = [Goal("second", 3)] };
        var third = first with { EventId = new("third-event"), Goals = [Goal("third", 3), Goal("unearned", 5, false)] };
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        workspace = workspace with
        {
            Events = [first, second, third],
            Selected = detail with { Summary = detail.Summary with { EarnedStars = 12 } }
        };

        Assert.Equal(4, CareerUiProjection.Project(workspace, Content).ClaimedStars);
        Assert.Equal(12, CareerUiProjection.TotalClaimedStars(workspace));
        workspace = workspace with { Selected = workspace.Selected! with { CurrentEvent = third } };
        Assert.Equal(12, CareerUiProjection.TotalClaimedStars(workspace));
    }

    [Theory]
    [InlineData(false, " is-unmet", "", " is-unmet")]
    [InlineData(true, "", " is-unmet", "")]
    public async Task Event_detail_marks_only_the_unmet_entry_requirements(bool hasPrerequisiteStar,
        string gradeClass, string starsClass, string prerequisiteClass)
    {
        var first = CreateEventView() with { EventId = new("first"), Title = "First qualifier", Goals = [] };
        var second = first with
        {
            EventId = new("second"), Title = "Second qualifier",
            Goals = [new(new("second-goal"), "Finish", 1, null, hasPrerequisiteStar)]
        };
        var other = first with
        {
            EventId = new("other"), Goals = [new(new("other-goal"), "Finish", 3, null, !hasPrerequisiteStar)]
        };
        var content = Content with
        {
            Definition = Content.Definition with
            {
                Type = EventType.Championship,
                RequiredGrade = LicenseGrade.D,
                StarsRequired = 3,
                Prerequisites = [first.EventId, second.EventId]
            }
        };
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        workspace = workspace with
        {
            Selected = detail with { Summary = detail.Summary with
                { Grade = hasPrerequisiteStar ? LicenseGrade.D : LicenseGrade.R, EarnedStars = hasPrerequisiteStar ? 1 : 3 } },
            Events = [CreateEventView() with { Type = EventType.Championship, RequiredGrade = LicenseGrade.D, StarsRequired = 3 }, first, second, other]
        };
        var card = CareerUiProjection.Project(workspace, content);

        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new UiText(new UiPreferencesStore(Path.GetTempPath()))).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<CareerEventDetail>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CareerEventDetail.Projection)] = card
            }))).ToHtmlString());

        Assert.Matches($"""class="state-pill{gradeClass}">\s*D GRADE""", html);
        Assert.Matches($"""class="state-pill{starsClass}">\s*3 STARS TO ENTER""", html);
        Assert.Matches($"""class="state-pill{prerequisiteClass}">\s*Earn 1 star in First qualifier or Second qualifier""", html);
    }

    [Theory]
    [InlineData("AwaitingResult", true, false)]
    [InlineData("Interrupted", true, false)]
    [InlineData("EvidenceCaptured", false, false)]
    [InlineData("Failed", false, false)]
    [InlineData("PendingReview", true, true)]
    public void Active_weekend_status_survives_projection_without_treating_a_finished_weekend_as_running(string status, bool inProgress, bool resumed)
    {
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        var attempt = new AttemptId("running-weekend");
        workspace = workspace with
        {
            Selected = detail with
            {
                Summary = detail.Summary with { ActiveAttemptId = attempt, ActiveEventId = Content.Definition.Id },
                Execution = new(attempt, "run", DateTime.UtcNow, true, "setup", "eligible", "layout", 11, "track", status, "", [])
                    { AwaitingResumeResult = resumed }
            }
        };

        var view = CareerUiProjection.Project(workspace, Content);
        Assert.Equal(inProgress, view.WeekendIsRunning);
        Assert.False((view with { IsEnrolled = false }).WeekendIsRunning);
        Assert.False(view.WeekendInProgress);
        Assert.True((view with { HasUsableSave = true }).WeekendInProgress);
    }

    [Fact]
    public void Projects_only_the_authored_event_without_inventing_a_career_or_progress()
    {
        var workspace = CreateWorkspace();

        var view = CareerUiProjection.Project(workspace, Content);

        Assert.True(view.ContentAvailable);
        Assert.Equal(Content.Definition.Title, view.Title);
        Assert.Equal(Content.Definition.Stages[0].RaceInfo!.Venue, view.Venue);
        Assert.Equal("GT3", view.Car);
        Assert.Equal(5, view.QualifyingMinutes);
        Assert.Equal(3, view.RaceMinutes);
        Assert.Null(view.ManualAiStrength);
        Assert.Equal(0, view.AiEventDelta);
        Assert.True(view.IsDryDay);
        Assert.Equal(LicenseGrade.R, view.RequiredGrade);
        Assert.Equal(0, view.StarsRequired);
        Assert.Equal(3, view.AvailableStars);
        Assert.Null(view.Career);
        Assert.Null(view.ClaimedStars);
        Assert.False(view.CanEnroll);
        Assert.Contains("formal career", view.EnrollmentBlockedReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(view.CanStart);
        Assert.Contains("initial AI", view.StartBlockedReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(view.CanSettle);
        Assert.Empty(view.FormalCareers);
    }

    [Fact]
    public void Formal_career_can_request_explicit_enrollment_but_unresolved_mapping_keeps_start_blocked()
    {
        var workspace = CreateWorkspace(withCareer: true);

        var view = CareerUiProjection.Project(workspace, Content);

        Assert.NotNull(view.Career);
        Assert.True(view.CanEnroll);
        Assert.False(view.IsEnrolled);
        Assert.Equal(0, view.ClaimedStars);
        Assert.False(view.CanStart);
        Assert.Contains("exact track", view.StartBlockedReason, StringComparison.Ordinal);
        Assert.False(view.CanSettle);
        Assert.Single(view.FormalCareers);
        Assert.False(view.FormalCareers[0].OwnershipConfirmed);
    }

    [Fact]
    public void Synthetic_fixture_claims_are_never_projected_as_formal_progress()
    {
        var workspace = CreateWorkspace(withCareer: true, synthetic: true);

        var view = CareerUiProjection.Project(workspace, Content);

        Assert.True(view.IsSyntheticCareer);
        Assert.Null(view.Career);
        Assert.Null(view.ClaimedStars);
        Assert.All(view.Goals, goal => Assert.False(goal.Claimed));
        Assert.False(view.CanEnroll);
        Assert.Empty(view.FormalCareers);
    }

    [Fact]
    public void Start_needs_reviewed_mapping_and_capability_but_does_not_need_lifecycle_proof()
    {
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        var attempt = new AttemptId("active");
        var mapping = Content.ResolveExecutionMapping(new(Content.Execution.TrackAssetId,
            Content.Execution.CarAssetId, Path.Combine(Path.GetTempPath(), "offline-track.mas"),
            "REVIEWED_SCENE", Content.Execution.CarAssetId + ".VEH", "offline reviewed test"));
        var summary = detail.Summary with { ActiveAttemptId = attempt, ActiveEventId = Content.Definition.Id };
        workspace = workspace with
        {
            Selected = detail with { Summary = summary, DefaultExecutionMapping = mapping },
            Capabilities = CareerCapabilities.IsolatedTest
        };
        Assert.True(CareerUiProjection.Project(workspace, Content).CanStart);
        Assert.False(CareerUiProjection.Project(workspace, Content).CanSettle);
        Assert.False(CareerUiProjection.Project(workspace with { Capabilities = CareerCapabilities.Current }, Content).CanStart);
        Assert.Contains("activation guard", CareerUiProjection.Project(workspace with { Capabilities = CareerCapabilities.Current }, Content).StartBlockedReason);
        workspace = workspace with
        {
            Selected = workspace.Selected with
            {
                Binding = new(Content.Definition.Id, attempt, new StageId("stage"), DateTime.UtcNow, "sha", []),
                Execution = new(attempt, "run", DateTime.UtcNow, true, "setup", "eligible", "layout", 11, "track", "EvidenceCaptured", "", [])
            },
            Capabilities = CareerCapabilities.IsolatedTest with { SettlementEnabled = true }
        };
        Assert.False(CareerUiProjection.Project(workspace, Content).CanStart);
        Assert.False(CareerUiProjection.Project(workspace, Content).CanSettle);
        workspace = workspace with { Selected = workspace.Selected with { Lifecycle = new("Recorded", "", []) } };
        Assert.True(CareerUiProjection.Project(workspace, Content).CanSettle);
        workspace = workspace with { Selected = workspace.Selected with {
            Audits = [new CareerAuditView("audit", attempt, ResultState.Finished, "fp", DateTime.UtcNow)] } };
        // A series keeps the attempt ID across rounds; a previous round's audit must not block this one.
        Assert.True(CareerUiProjection.Project(workspace, Content).CanSettle);
        var raceSession = new SessionId("current-race");
        workspace = workspace with { Selected = workspace.Selected with {
            Binding = workspace.Selected.Binding! with { Sessions = [new(raceSession, SessionKind.Race, "Settled")] },
            Receipts = [new(CareerReceiptSource.VerifiedLmu, raceSession, SessionKind.Race,
                ResultState.Finished, [], "fp", 1, null, false, 1, DateTime.UtcNow)] } };
        Assert.False(CareerUiProjection.Project(workspace, Content).CanSettle);
    }

    [Fact]
    public void Series_between_rounds_uses_current_frozen_execution_and_can_begin()
    {
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        var attempt = new AttemptId("series-attempt");
        var execution = Content.Execution with { Ai = AiProfile.Manual(90, 4) };
        var mapping = Content.ResolveExecutionMapping(new(Content.Execution.TrackAssetId,
            Content.Execution.CarAssetId, Path.Combine(Path.GetTempPath(), "offline-track.mas"),
            "REVIEWED_SCENE", Content.Execution.CarAssetId + ".VEH", "offline reviewed test"));
        workspace = workspace with { Capabilities = CareerCapabilities.IsolatedTest, Selected = detail with {
            Summary = detail.Summary with { ActiveAttemptId = attempt, ActiveEventId = Content.Definition.Id },
            Series = new(2, 3, 25, "Round two", "Second venue", new("round-two"), execution),
            DefaultExecutionMapping = mapping,
            Audits = [new("first-round", attempt, ResultState.Finished, "fp", DateTime.UtcNow)] } };
        var card = CareerUiProjection.Project(workspace, Content);
        Assert.Equal(Content.Execution.Season, card.Season);
        Assert.Equal(Content.Execution.GridClasses, card.GridClasses);
        Assert.Equal(Content.Execution.GridMode, card.GridMode);
        Assert.Equal("Second venue", card.Venue);
        Assert.Equal(4, card.AiEventDelta);
        Assert.True(CareerUiProjection.CanBeginWeekend(workspace, card));
        Assert.Equal("is-available", CareerNodeAppearance.For(card, true).CssClass);
    }

    [Fact]
    public void Series_uses_locked_car_and_only_its_frozen_track_mapping()
    {
        var execution = Content.Execution;
        var mapping = new ReviewedMapping(execution.TrackAssetId, execution.CarAssetId,
            Path.Combine(Path.GetTempPath(), "track.mas"), "SCENE", execution.CarAssetId + ".VEH", "test");
        var dispatch = new DispatchProfile(DispatchProfile.Version, mapping, "", "", [],
            ImmutableDictionary<string, LmuSessionPhase>.Empty);
        var series = new CareerSeriesView(2, 3, 25, "Round", "Venue", new("round"), execution) { Dispatch = dispatch };
        Assert.Equal(execution.CarAssetId, CareerUiProjection.SessionCarFor(series, "different-garage-car"));
        Assert.Equal("different-garage-car", CareerUiProjection.SessionCarFor(null, "different-garage-car"));
        Assert.Same(dispatch, CareerUiProjection.FrozenSeriesDispatch(series));
        Assert.Null(CareerUiProjection.FrozenSeriesDispatch(series with { Dispatch = null }));
        Assert.Null(CareerUiProjection.FrozenSeriesDispatch(series with { Dispatch = dispatch with { ReviewedMapping = mapping with { TrackAssetId = "wrong-track" } } }));
    }

    [Fact]
    public void Recorded_current_qualifying_finality_can_settle_without_native_id_or_race_finality()
    {
        var workspace = CreateWorkspace(withCareer: true);
        var detail = workspace.Selected!;
        var attempt = new AttemptId("series-attempt");
        var qualifying = new SessionId("current-q");
        var binding = new CareerBindingView(Content.Definition.Id, attempt, new("round-2"), DateTime.UtcNow, "sha",
            [new(qualifying, SessionKind.Qualifying, "Collected"), new(new("current-r"), SessionKind.Race, "Pending")]);
        detail = detail with
        {
            Summary = detail.Summary with { ActiveAttemptId = attempt, ActiveEventId = Content.Definition.Id },
            Binding = binding,
            Execution = new(attempt, "run", DateTime.UtcNow, true, "setup", "eligible", "layout", 11, "track", "Interrupted", "", []),
            Audits = [new("previous-round", attempt, ResultState.Finished, "fp", DateTime.UtcNow)],
            Finalities = [], Lifecycle = new("Unknown", "", [])
        };
        workspace = workspace with { Selected = detail, Capabilities = CareerCapabilities.IsolatedTest with { SettlementEnabled = true } };
        var ready = new CareerReadiness(detail.Summary.CareerId, attempt, qualifying, SessionKind.Qualifying,
            CareerReadinessState.SettlementBlocked, true, true, true, true, false, false, "recorded");
        Assert.False(CareerUiProjection.Project(workspace, Content).CanSettle);
        Assert.True(CareerUiProjection.Project(workspace, Content, qualifyingReadiness: ready).CanSettle);
        Assert.False(CareerUiProjection.Project(workspace, Content, qualifyingReadiness: ready with { FinalityPresent = false }).CanSettle);
        Assert.False(CareerUiProjection.Project(workspace, Content, qualifyingReadiness: ready with { EvidenceCollected = false }).CanSettle);
        Assert.False(CareerUiProjection.Project(workspace, Content, qualifyingReadiness: ready with { SessionId = new("previous-q") }).CanSettle);
    }

    [Fact]
    public void Combined_entry_requires_capability_and_mapping_but_not_a_separate_enroll_click()
    {
        var workspace = CreateWorkspace(withCareer: true);
        var mapping = Content.ResolveExecutionMapping(new(Content.Execution.TrackAssetId,
            Content.Execution.CarAssetId, Path.Combine(Path.GetTempPath(), "offline-track.mas"),
            "REVIEWED_SCENE", Content.Execution.CarAssetId + ".VEH", "offline reviewed test"));
        workspace = workspace with
        {
            Capabilities = CareerCapabilities.IsolatedTest,
            Selected = workspace.Selected! with { DefaultExecutionMapping = mapping }
        };
        var card = CareerUiProjection.Project(workspace, Content);
        Assert.False(card.IsEnrolled);
        Assert.True(CareerUiProjection.CanBeginWeekend(workspace, card));
        Assert.False(CareerUiProjection.CanBeginWeekend(workspace with { Capabilities = CareerCapabilities.Current }, card));
        Assert.True(CareerUiProjection.CanBeginWeekend(workspace with { ActiveCareerId = new("another-career") }, card)); // opens an explicit preserve/restart decision
        Assert.False(CareerUiProjection.CanBeginWeekend(workspace, card with { IsSyntheticCareer = true }));
        Assert.False(CareerUiProjection.CanBeginWeekend(workspace, card with { CanEnroll = false }));
        var busyWorkspace = workspace with { ActiveCareerId = new("another-career") };
        Assert.False(CareerUiProjection.CanBeginWeekend(busyWorkspace, card with { CanEnroll = false, MapRequirementsMet = false }));
        var unowned = new LmuAsset(card.TrackAssetId, card.Venue, [card.Venue], false) { DlcAppId = 123 };
        var blocked = CareerUiProjection.WeekendTrackBlockedReason(Content, card, [unowned]);
        Assert.Contains("Required track DLC is missing", blocked);
        Assert.False(CareerUiProjection.CanBeginWeekend(workspace, card, blocked));
        Assert.Empty(CareerUiProjection.WeekendTrackBlockedReason(Content, card, [unowned with { Owned = true }]));
    }

    [Fact]
    public async Task Missing_later_round_DLC_disables_start_even_when_switching_an_active_weekend()
    {
        var first = Content.Definition.Stages[0];
        var later = new StageDefinition(new("dlc-round"), "DLC round", [])
            { RaceInfo = new("DLC circuit", "Qualifying + Race", 10) };
        var series = Content with
        {
            Definition = Content.Definition with { Type = EventType.Championship, Stages = [first, later] },
            StageExecutions = [new(first.Id, Content.Execution), new(later.Id, Content.Execution with { TrackAssetId = "dlc-track" })]
        };
        var workspace = CreateWorkspace(withCareer: true) with
            { ActiveCareerId = new("another-career"), Capabilities = CareerCapabilities.IsolatedTest };
        var mapping = Content.ResolveExecutionMapping(new(Content.Execution.TrackAssetId,
            Content.Execution.CarAssetId, Path.Combine(Path.GetTempPath(), "offline-track.mas"),
            "REVIEWED_SCENE", Content.Execution.CarAssetId + ".VEH", "offline reviewed test"));
        var card = CareerUiProjection.Project(workspace, series, mapping);
        Assert.True(CareerUiProjection.CanBeginWeekend(workspace, card));
        LmuAsset[] tracks = [new(card.TrackAssetId, card.Venue, [card.Venue], true),
            new("dlc-track", "DLC circuit", ["DLC circuit"], false) { DlcAppId = 123 }];
        var reason = CareerUiProjection.WeekendTrackBlockedReason(series, card, tracks);
        Assert.Contains("Required track DLC is missing: DLC circuit", reason);
        Assert.Empty(CareerUiProjection.WeekendTrackBlockedReason(series, card, tracks, selectedRoundOnly: true));

        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new UiText(new UiPreferencesStore(Path.GetTempPath()))).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<CareerEventDetail>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CareerEventDetail.Projection)] = card,
                [nameof(CareerEventDetail.ConnectionReady)] = true,
                [nameof(CareerEventDetail.CarReady)] = true,
                [nameof(CareerEventDetail.TrackBlockedReason)] = reason,
                [nameof(CareerEventDetail.CanBeginWeekend)] = CareerUiProjection.CanBeginWeekend(workspace, card, reason),
                [nameof(CareerEventDetail.CanManageExistingAttempt)] = true,
                [nameof(CareerEventDetail.CanSwitchWeekend)] = true,
                [nameof(CareerEventDetail.StartBusy)] = true,
                [nameof(CareerEventDetail.SessionBlockedReason)] = reason,
            }))).ToHtmlString());
        Assert.Contains("class=\"event-launch-primary\" type=\"button\" disabled", html);
        Assert.Contains($"class=\"state-pill is-unmet\">{reason}</span>", html);
    }

    [Theory]
    [InlineData("Interrupted", false, "Check results")]
    [InlineData("EvidenceCaptured", true, "Settle results")]
    public async Task Results_offers_the_matching_player_action_for_the_active_weekend(
        string status, bool ready, string action)
    {
        var workspace = CreateWorkspace(withCareer: true) with { Capabilities = CareerCapabilities.Production };
        var detail = workspace.Selected!;
        var attempt = new AttemptId("restarted-weekend");
        workspace = workspace with { Selected = detail with
        {
            Summary = detail.Summary with { ActiveAttemptId = attempt, ActiveEventId = Content.Definition.Id },
            Binding = new(Content.Definition.Id, attempt, Content.Definition.Stages[0].Id, DateTime.UtcNow, "content", []),
            Execution = new(attempt, "restored-run", DateTime.UtcNow, true, "setup", "eligible", "layout",
                11, "track", status, null, [], 123)
        } };
        var projection = CareerUiProjection.Project(workspace, Content);
        Assert.Equal(ready, projection.CanSettle);
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new UiText(new UiPreferencesStore(Path.GetTempPath()))).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<CareerResultsPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CareerResultsPanel.Workspace)] = workspace,
                [nameof(CareerResultsPanel.Projection)] = projection
            }))).ToHtmlString());
        Assert.Contains($">{action}</button>", html);
        Assert.DoesNotContain(ready ? ">Check results</button>" : ">Settle results</button>", html);
    }

    [Fact]
    public void Safety_history_uses_stored_grade_transitions_and_chronological_receipts()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var first = new CareerReceiptView(CareerReceiptSource.VerifiedLmu, new("history-1"), SessionKind.Race,
            ResultState.Finished, [], "first", 1, null, false, 1, now);
        var second = first with { SessionId = new("history-2"), SettledAtUtc = now.AddMinutes(10) };
        career = career with
        {
            Summary = career.Summary with { SyntheticFixture = false, Grade = LicenseGrade.D, GradeScore = 2.55m },
            Receipts = [second, first],
            Ledger = [new(first.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 100, 0, 0, 0, false, "C")
                { SafetyChange = .45m, SafetyGradeSteps = 0 },
                new(second.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 100, 0, 0, 0, false, "C")
                { SafetyChange = .20m, SafetyGradeSteps = 1 }]
        };

        var points = CareerSafetyHistory.Build(career);

        Assert.Equal(2, points.Count);
        Assert.Equal(2.95m, points[0].Score);
        Assert.Equal(LicenseGrade.R, points[0].Grade);
        Assert.Equal(2.55m, points[1].Score);
        Assert.Equal(LicenseGrade.D, points[1].Grade);
        Assert.Equal(first.SessionId, points[0].SessionId);
        Assert.Equal(2.50m, points[0].BeforeScore);
        Assert.Equal(2.95m, points[1].BeforeScore);
        Assert.Equal(LicenseGrade.R, points[1].BeforeGrade);
        var weekend = career with { Receipts = [second with { AttemptId = new("weekend") }, first with { AttemptId = new("weekend") }] };
        Assert.Equal(second.SessionId, Assert.Single(CareerSafetyHistory.BuildWeekends(weekend)).SessionId);
        Assert.Equal(2, CareerSafetyHistory.BuildWeekends(career).Count);
        Assert.Equal("D 2.55", points[1].AfterLabel);
        Assert.Empty(CareerSafetyHistory.Build(career with
            { Summary = career.Summary with { GradeScore = 2.60m } }));
        Assert.Empty(CareerSafetyHistory.Build(career with { Ledger = [career.Ledger[0]] }));
    }

    [Fact]
    public void Results_merge_real_history_with_receipts_and_do_not_award_the_same_goal_twice()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var goal = Content.Definition.Stages[0].Goals[0];
        var first = new CareerReceiptView(CareerReceiptSource.VerifiedLmu, new("race-1"), SessionKind.Race,
            ResultState.Finished, [goal.Id], "receipt-1", 1, "SHA1:123", false, 16, now)
            { GoalDetails = [new(goal.Id, goal.Title, goal.Stars, goal.Predicate, CareerReceiptGoalStatus.Met)] };
        var second = first with { SessionId = new("race-2"), EvidenceSummary = "SHA2:123", SettledAtUtc = now.AddMinutes(10) };
        career = career with
        {
            Receipts = [first, second],
            Ledger = [new(first.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 66, 0, 0, 0, false, "C") { SafetyChange = 0.124m },
                new(second.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 66, 11, 11, 0, false, "CX") { SafetyChange = -0.032273m }]
        };
        var document = LmuResultParser.Parse("""<rFactorXML><RaceResults><TrackVenue>Monza</TrackVenue><Race><Driver><isPlayer>1</isPlayer><ClassPosition>16</ClassPosition></Driver></Race></RaceResults></rFactorXML>""");

        var rows = CareerResultsProjection.Build(career, [new("SHA1", document), new("SHA2", document)], null, null);

        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.True(row.Settled));
        Assert.Equal(1, rows.Sum(row => row.AwardedStars));
        Assert.Equal(2, rows.Count(row => row.Goals.Any(goal => goal.Achieved)));
        Assert.Equal("+0.12", rows.Single(row => row.Key == "receipt:race-1").Safety);
        Assert.Equal("−0.03", rows.Single(row => row.Key == "receipt:race-2").Safety);
        var smallChange = career with { Ledger = [career.Ledger[0], career.Ledger[1] with { SafetyChange = .00093193552834624m }] };
        Assert.Equal("0.00", CareerResultsProjection.Build(smallChange, [], null, null)
            .Single(row => row.Key == "receipt:race-2").Safety);
    }

    [Fact]
    public void Failed_unloaded_attempt_does_not_create_results_for_reserved_sessions()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var attempt = new AttemptId("failed");
        var run = new LmuRun
        {
            RunId = "failed-run", CreatedAtUtc = now, Status = LmuRunStatus.Failed,
            Request = new("wec2025", "track", "car", "GT3", ["GT3"], 18, 89, 1,
                [new(SessionKind.Qualifying, TimeSpan.FromMinutes(5)), new(SessionKind.Race, TimeSpan.FromMinutes(10))])
        };
        career = career with
        {
            Execution = new(attempt, run.RunId, now, true, "setup", "eligible", "layout", 11, "track", "Failed", "", []),
            ClosedAttempts = [new(attempt, Content.Definition.Id, run.RunId, now, now, "failed",
                [new(new("q"), SessionKind.Qualifying, null, null), new(new("r"), SessionKind.Race, null, null)])]
        };
        Assert.Empty(CareerResultsProjection.Build(career, [], run, null));
        var withEvidence = career with { ClosedAttempts = [career.ClosedAttempts[0] with
            { Sessions = [new(new("q"), SessionKind.Qualifying, "real-xml", 3)] }] };
        Assert.Equal("Race weekend", Assert.Single(CareerResultsProjection.Build(withEvidence, [], null, null)).Title);
    }

    [Fact]
    public void Unsettled_resumed_results_display_the_latest_branch_without_replacing_the_original_run_evidence()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var attempt = new AttemptId("resumed");
        var run = new LmuRun
        {
            RunId = "resumed-run", CreatedAtUtc = now, Status = LmuRunStatus.PendingReview,
            Request = new("wec2025", "track", "car", "GT3", ["GT3"], 18, 89, 1,
                [new(SessionKind.Race, TimeSpan.FromMinutes(10))]),
            Sessions = [new() { Kind = SessionKind.Race, Status = LmuRunSessionStatus.Collected,
                Evidence = new("original.xml", "", "original", 1, now), Result = new(5, false, 0, []) }]
        };
        career = career with
        {
            Binding = new(Content.Definition.Id, attempt, new("stage"), now, "sha", []),
            Execution = new(attempt, run.RunId, now, true, "setup", "eligible", "layout", 11, "track", "PendingReview", "",
                [new(new("race"), SessionKind.Race, "Collected", "resumed-leaf", 1)])
                { ResumeResultRecorded = true }
        };
        var terminal = LmuResultParser.Parse("""<rFactorXML><RaceResults><TrackVenue>Monza</TrackVenue><Race><Driver><isPlayer>1</isPlayer><ClassPosition>19</ClassPosition><Laps>4</Laps><BestLapTime>115.607</BestLapTime><FinishStatus>DNF</FinishStatus></Driver></Race></RaceResults></rFactorXML>""");

        var row = Assert.Single(CareerResultsProjection.Build(career, [new("resumed-leaf", terminal)], run, null));

        Assert.Equal("DNF reported", row.Status);
        Assert.Equal(19, row.Position);
        Assert.Equal(4, row.Laps);
        Assert.False(row.Settled);
        Assert.Equal(0, row.AwardedStars);
        Assert.Equal("original", Assert.Single(run.Sessions).Evidence!.Sha256);

        var save = new CareerMatchedSave(new("race"), SessionKind.Race, DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(19), 17, 16, 1, TimeSpan.FromSeconds(162.968), "Saved car");
        var resume = new CareerResumeState(career.Summary.CareerId, attempt, true, "Matched save") { MatchedSave = save };
        var savedRow = Assert.Single(CareerResultsProjection.Build(career, [new("resumed-leaf", terminal)], run, null, resume: resume));
        Assert.Equal("Save detected", savedRow.Status);
        Assert.Equal("Not settled", savedRow.Safety);
        Assert.Equal(save, savedRow.SavedProgress);
        Assert.Equal(16, savedRow.Position);
        Assert.Equal(1, savedRow.Laps);
        Assert.Equal("DNF reported", Assert.Single(CareerResultsProjection.Build(career,
            [new("resumed-leaf", terminal)], run, null, resume: resume with { AttemptId = new("other") })).Status);
        var finished = terminal with { Player = terminal.Player! with { FinishStatus = "Finished Normally" } };
        Assert.Equal("Result recorded", Assert.Single(CareerResultsProjection.Build(career,
            [new("resumed-leaf", finished)], run, null, resume: resume)).Status);
    }

    [Fact]
    public void Receipt_goal_details_distinguish_unavailable_unknown_and_not_met_without_inventing_rewards()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var goal = Content.Definition.Stages[0].Goals[0];
        CareerReceiptView Receipt(string id, bool available,
            ImmutableArray<CareerReceiptGoalDetail> details) =>
            new(CareerReceiptSource.VerifiedLmu, new(id), SessionKind.Race, ResultState.Finished,
                [goal.Id], id, 1, "SHA:1", false, 1, now)
            {
                GoalDetails = details,
                GoalDetailsAvailable = available
            };

        var unavailable = Receipt("unavailable", false,
            [new(goal.Id, goal.Title, 0, goal.Predicate, CareerReceiptGoalStatus.Unavailable)]);
        var unknown = Receipt("unknown", true,
            [new(goal.Id, goal.Title, goal.Stars, goal.Predicate, CareerReceiptGoalStatus.Unknown)]);
        var notMet = Receipt("not-met", true,
            [new(goal.Id, goal.Title, goal.Stars, goal.Predicate, CareerReceiptGoalStatus.NotMet)]);
        var noDetail = Receipt("no-detail", false, []);
        var noTargets = Receipt("no-targets", true, []);

        var rows = CareerResultsProjection.Build(career with { Receipts = [unavailable, unknown, notMet, noDetail, noTargets] },
            [], null, null);

        Assert.Equal(ResultGoalStatus.Unavailable, rows.Single(r => r.Key == "receipt:unavailable").Goals.Single().Status);
        Assert.Equal(ResultGoalStatus.Unknown, rows.Single(r => r.Key == "receipt:unknown").Goals.Single().Status);
        Assert.Equal(ResultGoalStatus.NotMet, rows.Single(r => r.Key == "receipt:not-met").Goals.Single().Status);
        Assert.All(rows, row => Assert.Equal(0, row.AwardedStars));
        var missing = rows.Single(r => r.Key == "receipt:no-detail");
        Assert.Empty(missing.Goals);
        Assert.Contains("unavailable", missing.StarsExplanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no star targets", rows.Single(r => r.Key == "receipt:no-targets").StarsExplanation,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Weekend_results_keep_safety_transitions_and_claims_separate_from_the_next_attempt()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var now = DateTime.UtcNow;
        var attempt = new AttemptId("finished-weekend");
        var goal = Content.Definition.Stages[0].Goals[0];
        var previous = new CareerReceiptView(CareerReceiptSource.VerifiedLmu, new("previous-race"), SessionKind.Race,
            ResultState.Finished, [goal.Id], "previous", 1, null, false, 16, now)
            { AttemptId = new("previous-weekend"),
                GoalDetails = [new(goal.Id, goal.Title, goal.Stars, goal.Predicate, CareerReceiptGoalStatus.Met)] };
        var qualifying = previous with { SessionId = new("current-q"), AttemptId = attempt,
            Kind = SessionKind.Qualifying, GoalsMet = [], ClassPosition = 15, EvidenceSummary = "Q:1", SettledAtUtc = now.AddMinutes(10) };
        var race = previous with { SessionId = new("current-r"), AttemptId = attempt,
            ClassPosition = 6, EvidenceSummary = "R:1", SettledAtUtc = now.AddMinutes(20) };
        var nextAttempt = new AttemptId("next-weekend");
        var run = new LmuRun
        {
            RunId = "next-run", CreatedAtUtc = now.AddMinutes(30), Status = LmuRunStatus.AwaitingResult,
            Request = new("wec2025", "track", "car", "GT3", ["GT3"], 18, 95, 1,
                [new(SessionKind.Qualifying, TimeSpan.FromMinutes(5)), new(SessionKind.Race, TimeSpan.FromMinutes(10))])
        };
        career = career with
        {
            Summary = career.Summary with { GradeScore = 2.70m },
            Receipts = [race, previous, qualifying],
            Ledger = [new(previous.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 66, 0, 0, 0, false, "C")
                    { SafetyChange = .10m, SafetyGradeSteps = 0 },
                new(qualifying.SessionId, SessionKind.Qualifying, FactSource.VerifiedLmu, 33, 0, 0, 0, false, "C")
                    { SafetyChange = .07m, SafetyGradeSteps = 0 },
                new(race.SessionId, SessionKind.Race, FactSource.VerifiedLmu, 66, 8, 8, 0, false, "CXXXXXXXX")
                    { SafetyChange = .03m, SafetyGradeSteps = 0 }],
            Audits = [new("current-audit", attempt, ResultState.Finished, "fp", now.AddMinutes(20))],
            Binding = new(Content.Definition.Id, nextAttempt, new("stage"), now, "sha", []),
            Execution = new(nextAttempt, run.RunId, now, true, "setup", "eligible", "layout", 11, "track", "AwaitingResult", "", [])
        };

        var rows = CareerResultsProjection.Build(career, [], run, null);
        var weekend = rows.Where(r => r.AttemptId == attempt).OrderBy(r => r.Kind).ToArray();
        Assert.Equal(2, weekend.Length);
        Assert.Equal(15, weekend[0].Position);
        Assert.Equal(6, weekend[1].Position);
        Assert.Equal(2.60m, weekend[0].SafetyRating!.BeforeScore);
        Assert.Equal(2.67m, weekend[0].SafetyRating!.Score);
        Assert.Equal(2.67m, weekend[1].SafetyRating!.BeforeScore);
        Assert.Equal(2.70m, weekend[1].SafetyRating!.Score);
        Assert.Equal(0, weekend[1].AwardedStars);
        Assert.Contains("already claimed", weekend[1].StarsExplanation);
        Assert.All(weekend, row => Assert.False(row.CurrentAttempt));
        Assert.Equal(2, rows.Count(r => r.CurrentAttempt && r.AttemptId == nextAttempt && !r.Settled));
        Assert.All(CareerResultsProjection.Build(career with { Ledger = [] }, [], run, null), row => Assert.Null(row.SafetyRating));
        Assert.DoesNotContain(CareerResultsProjection.Build(career with { Binding = null, Execution = null }, [], run, null),
            row => row.CurrentAttempt || row.AttemptId == nextAttempt);

        var raceXml = LmuResultParser.Parse("""<rFactorXML><RaceResults><TrackVenue>Monza</TrackVenue><Race><Driver><isPlayer>1</isPlayer><Position>7</Position><ClassPosition>6</ClassPosition><GridPos>18</GridPos><ClassGridPos>12</ClassGridPos><Laps>2</Laps><BestLapTime>115.800</BestLapTime></Driver></Race></RaceResults></rFactorXML>""");
        var qXml = LmuResultParser.Parse("""<rFactorXML><RaceResults><Qualify><Driver><isPlayer>1</isPlayer><Laps>0</Laps></Driver></Qualify></RaceResults></rFactorXML>""");
        var summary = CareerWeekendSummary.Build(career, [new("Q", qXml), new("R", raceXml)], attempt)!;
        Assert.Equal(2, summary.Sessions.Length);
        var qRow = summary.Sessions[0];
        var raceRow = summary.Sessions[1];
        Assert.Equal(0, qRow.Laps); // Reported zero is distinct from a missing XML field.
        Assert.Null(qRow.ClassGridPosition);
        Assert.Null(qRow.BestLap);
        Assert.Equal(12, raceRow.ClassGridPosition);
        Assert.Equal(18, raceRow.OverallGridPosition);
        Assert.Equal(7, raceRow.OverallPosition);
        Assert.Equal(2, raceRow.Laps);
        Assert.Equal(TimeSpan.FromSeconds(115.8), raceRow.BestLap);
        Assert.Equal(8, raceRow.ActualX); // From the ledger, not contact-report count (zero here).
        Assert.Equal("R 2.67", raceRow.SafetyRating!.BeforeLabel);
        Assert.Null(CareerWeekendSummary.Build(career, [], nextAttempt));
        Assert.Null(CareerWeekendSummary.Build(career, [], attempt)!.Sessions[0].Laps);
    }

    [Fact]
    public void Weekend_summary_notices_ignore_existing_audits_and_dismiss_each_new_completion_once()
    {
        var career = CreateWorkspace(withCareer: true).Selected!;
        var oldAudit = new CareerAuditView("old", new("old-attempt"), ResultState.Finished, "old", DateTime.UtcNow);
        var newAudit = new CareerAuditView("new", new("new-attempt"), ResultState.Finished, "new", DateTime.UtcNow.AddMinutes(1));
        career = career with { Audits = [oldAudit] };
        var notices = new CareerWeekendSummaryNotices();
        notices.Observe(career);
        Assert.Null(notices.Pending(career.Summary.CareerId));
        career = career with { Audits = [oldAudit, newAudit] };
        notices.Observe(career);
        Assert.Equal(newAudit.AttemptId, notices.Pending(career.Summary.CareerId));
        notices.Dismiss(career.Summary.CareerId, newAudit.AttemptId);
        notices.Observe(career);
        Assert.Null(notices.Pending(career.Summary.CareerId));
        var restarted = new CareerWeekendSummaryNotices();
        restarted.Observe(career);
        Assert.Null(restarted.Pending(career.Summary.CareerId));
    }

    [Fact]
    public async Task Game_started_sessions_never_enter_results_without_an_app_record()
    {
        var root = Path.Combine(Path.GetTempPath(), "opencode", "history-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string xml = """<rFactorXML><RaceResults><TrackVenue>Monza</TrackVenue><Practice1><Driver><isPlayer>1</isPlayer><ClassPosition>4</ClassPosition></Driver></Practice1></RaceResults></rFactorXML>""";
            await File.WriteAllTextAsync(Path.Combine(root, "practice.xml"), xml);
            await File.WriteAllTextAsync(Path.Combine(root, "duplicate.xml"), xml);
            await File.WriteAllTextAsync(Path.Combine(root, "qualifying.xml"), xml.Replace("Practice1", "Qualify1"));
            await File.WriteAllTextAsync(Path.Combine(root, "invalid.xml"), "incomplete");

            var history = await LmuSessionHistoryReader.ReadAsync(root);
            var rows = CareerResultsProjection.Build(null, history.Entries, null, null);

            Assert.Equal(2, history.Entries.Count);
            Assert.Empty(rows);
            Assert.NotEmpty(history.Warning);
            Assert.Equal("incomplete", await File.ReadAllTextAsync(Path.Combine(root, "invalid.xml")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task App_practice_completion_is_recorded_once_and_survives_restart_without_safety_scoring()
    {
        var root = Path.Combine(Path.GetTempPath(), "opencode", "practice-summary-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PracticeResultStore(root);
            var run = new LmuRun
            {
                RunId = "app-practice", CreatedAtUtc = DateTime.UtcNow,
                Status = LmuRunStatus.EvidenceCaptured,
                Request = new("wec2025", "track", "car", "GT3", ["GT3"], 18, 95, 1, [new(SessionKind.Practice, TimeSpan.FromMinutes(5))]),
                ExpectedTrackNames = ["Monza"],
                Sessions = [new() { Kind = SessionKind.Practice, Status = LmuRunSessionStatus.Collected,
                    Result = new(4, false, 0, [new(TimeSpan.FromSeconds(115), true)]) }]
            };
            await store.RecordAsync(run, new CareerId("career-test"));
            await store.RecordAsync(run, new CareerId("career-test"));
            var saved = await new PracticeResultStore(root).LoadAsync();
            var rows = CareerResultsProjection.Build(CreateWorkspace(withCareer: true).Selected, [], null, null, saved);

            var row = Assert.Single(rows);
            Assert.Equal(SessionKind.Practice, row.Kind);
            Assert.Equal("—", row.Safety);
            Assert.False(row.Settled);
            Assert.Equal(0, row.AwardedStars);
            Assert.Empty(CareerResultsProjection.Build(null, [], null, null, saved));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static CareerWorkspace CreateWorkspace(bool withCareer = false, bool synthetic = false)
    {
        var eventView = CreateEventView(claims: synthetic);
        CareerDetail? detail = null;
        CareerSummary[] careers = [];
        CareerId? selected = null;

        if (withCareer)
        {
            var summary = new CareerSummary(new CareerId("career-test"), LicenseGrade.R, 2.50m,
                OwnershipConfirmed: false, SyntheticFixture: synthetic, Revision: 0,
                ActiveAttemptId: null, ActiveEventId: null) { Entry = new CareerEntry("Test driver", 95, "Manual") };
            detail = new CareerDetail(summary, Content.Execution.Ai, eventView, eventView.Goals,
                Binding: null, Execution: null, Stages: [], Results: [], Ledger: [], Receipts: [],
                Audits: [], Reviews: [], ReviewDecisions: [], Finalities: [],
                Lifecycle: new CareerLifecycleView("Unknown", "No lifecycle proof.", []),
                DefaultExecutionMapping: Content.ResolveExecutionMapping(), DisabledReasons: []);
            careers = [summary];
            selected = summary.CareerId;
        }

        var availability = new OfficialContentAvailability(true, false, "Authorized test content", Content.Catalog);
        return new CareerWorkspace(availability, careers.ToImmutableArray(), ActiveCareerId: null,
            SelectedCareerId: selected, Selected: detail, Events: [eventView],
            Capabilities: CareerCapabilities.Current, DisabledReasons: []);
    }

    [Fact]
    public void Map_appearance_distinguishes_stars_gates_ownership_and_current_attempt()
    {
        var workspace = CreateWorkspace(withCareer: true);
        var card = CareerUiProjection.Project(workspace, Content);
        Assert.Equal("is-available", CareerNodeAppearance.For(card, true).CssClass);
        Assert.Equal("is-car-locked", CareerNodeAppearance.For(card, true, carAvailable: false).CssClass);
        Assert.Equal("is-available", CareerNodeAppearance.For(card, true, carAvailable: true).CssClass);
        Assert.Equal("is-unconfirmed", CareerNodeAppearance.For(card, true, carAvailable: null).CssClass);
        Assert.Equal("is-unconfirmed", CareerNodeAppearance.For(card).CssClass);
        Assert.Equal("is-rules-locked", CareerNodeAppearance.For(card with { MapRequirementsMet = false }, true).CssClass);
        Assert.Equal("is-dlc-missing", CareerNodeAppearance.For(card, false, true).CssClass);
        Assert.Equal("TRACK UNAVAILABLE", CareerNodeAppearance.For(card, false).Label);
        Assert.Equal("is-dlc-missing", CareerNodeAppearance.For(card with { MapRequirementsMet = false }, false).CssClass);
        Assert.Equal("is-completed", CareerNodeAppearance.For(card with { ClaimedStars = 1 }, true).CssClass);
        Assert.Equal("is-available", CareerNodeAppearance.For(card with { Result = ResultState.Finished }, true).CssClass);
        card = card with { IsEnrolled = true, Detail = card.Detail! with {
            Stages = [new(Content.Definition.Stages[0].Id, ParticipationState.InProgress, ResultState.None)] } };
        Assert.Equal("is-available", CareerNodeAppearance.For(card, true).CssClass);
        Assert.Equal("is-completed", CareerNodeAppearance.For(card with { ClaimedStars = 1 }, true).CssClass);
        Assert.Equal("is-available", CareerNodeAppearance.For(card with { Result = ResultState.EditionCompleted }, true).CssClass);
        card = card with { HasUsableSave = true };
        Assert.Equal("is-in-progress", CareerNodeAppearance.For(card, true).CssClass);
        Assert.Equal("is-in-progress", CareerNodeAppearance.For(card with { ClaimedStars = 1 }, true).CssClass);
        Assert.NotEqual("is-in-progress", CareerNodeAppearance.For(card with { IsEnrolled = false }, true).CssClass);
    }

    [Fact]
    public void Saved_progress_marks_only_its_bound_round_and_finished_without_stars_is_not_completed()
    {
        var card = CareerUiProjection.Project(CreateWorkspace(withCareer: true), Content);
        var round = Content.Definition.Stages[0];
        card = card with { IsEnrolled = true, HasUsableSave = true, Detail = card.Detail! with {
            Binding = new(Content.Definition.Id, new("saved-attempt"), round.Id, DateTime.UtcNow, "sha", []),
            Stages = [new(round.Id, ParticipationState.Participated, ResultState.Dnf)] } };

        Assert.Equal("is-in-progress", CareerNodeAppearance.For(card, true, round: round).CssClass);
        Assert.Equal("is-available", CareerNodeAppearance.For(card, true,
            round: round with { Id = new("other-round") }).CssClass);
        Assert.Equal("is-available", CareerNodeAppearance.For(card with { HasUsableSave = false }, true, round: round).CssClass);
        card = card with { HasUsableSave = false, Goals = card.Goals.Select(goal => goal with { Claimed = true }).ToImmutableArray() };
        Assert.Equal("is-completed", CareerNodeAppearance.For(card, true, round: round).CssClass);
    }

    private static CareerEventView CreateEventView(bool claims = false)
    {
        var goals = Content.Definition.Stages[0].Goals.Select(goal => new CareerGoalView(
            goal.Id, goal.Title, goal.Stars, goal.Predicate, Claimed: claims)).ToImmutableArray();
        return new CareerEventView(Content.Definition.Id, Content.Definition.Title,
            Content.Definition.Type, Content.Definition.RequiredGrade, Content.Definition.StarsRequired,
            Content.Definition.Prerequisites.ToImmutableArray(), Content.Definition.Stages[0].RaceInfo, goals);
    }
}
