using LMUPowerPack.App.Components;
using LMUPowerPack.App.Ui;
using LMUPowerPack.Domain;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LMUPowerPack.Tests;

public class EventInspectionTests
{
    private readonly ContentCatalog catalog = SyntheticFixture.BuildCatalog();
    private readonly CareerState career = OfflineMapPreview.Create();
    private MapNode Championship => MapProjection.Project(catalog, career).Single(n => n.Event.Id == SyntheticFixture.Championship);

    [Fact]
    public void Overall_goals_never_include_round_goals_or_claims()
    {
        var claimed = GoalClaiming.Claim(career, SyntheticFixture.ChampS1Win).Career;
        var view = EventInspection.Create(Championship, catalog, claimed);
        Assert.True(view.IsOverall);
        Assert.Null(view.Stage);
        Assert.Equal(SyntheticFixture.ChampOverall, Assert.Single(view.Goals).Id);
        Assert.Equal(0, view.ClaimedGoals);
        Assert.Equal(1, view.TotalStars);
        Assert.Contains("45 championship points", view.Goals[0].Title);
    }

    [Fact]
    public async Task Every_round_renders_only_its_own_race_information_and_goals()
    {
        foreach (var stage in Championship.Event.Stages)
        {
            var view = EventInspection.Create(Championship, catalog, career, stage.Id);
            Assert.Equal(stage.Title, view.Title);
            Assert.Equal(stage.Goals, view.Goals);
            Assert.Equal(stage.RaceInfo, view.RaceInfo);
            var html = await Render<EventDetail>(new()
            {
                ["Node"] = Championship, ["Career"] = career, ["Catalog"] = catalog,
                ["StageId"] = stage.Id, ["IsPreview"] = true
            });
            Assert.Contains(stage.Title, html);
            Assert.Contains(stage.RaceInfo!.Venue, html);
            Assert.Contains($"{stage.RaceInfo.DurationMinutes} min", html);
            Assert.Contains(stage.Goals[0].Title, html);
            Assert.DoesNotContain("45 championship points", html);
            foreach (var other in Championship.Event.Stages.Where(s => s.Id != stage.Id))
                Assert.DoesNotContain(other.Goals[0].Title, html);
        }
    }

    [Fact]
    public async Task Overall_component_renders_point_target_but_not_round_targets()
    {
        var html = await Render<EventDetail>(new() { ["Node"] = Championship, ["Career"] = career, ["Catalog"] = catalog });
        Assert.Contains("OVERALL GOALS", html);
        Assert.Contains("45 championship points", html);
        foreach (var stage in Championship.Event.Stages) Assert.DoesNotContain(stage.Goals[0].Title, html);
    }

    [Fact]
    public async Task Square_has_icon_only_state_and_a_unique_hover_anchor()
    {
        var stage = Championship.Event.Stages[1];
        var view = EventInspection.Create(Championship, catalog, career, stage.Id);
        var html = await Render<MapSquare>(new() { ["View"] = view, ["Career"] = career, ["Index"] = "02", ["IsSelected"] = true });
        Assert.Contains($"data-stage-id=\"{stage.Id.Value}\"", html);
        Assert.Contains($"data-hover-anchor=\"{view.Key}\"", html);
        Assert.DoesNotContain("data-route-anchor", html);
        Assert.Contains("aria-pressed=\"true\"", html);
        Assert.DoesNotContain("node-selection", html);
        Assert.DoesNotContain(">LOCKED<", html);
    }

    [Fact]
    public void Stage_state_comes_from_its_own_record_not_the_parent_result()
    {
        var stage = Championship.Event.Stages[0];
        var state = career with { Stages = career.Stages.Add(stage.Id, new(ParticipationState.Participated, ResultState.Finished)) };
        var view = EventInspection.Create(Championship, catalog, state, stage.Id);
        Assert.Equal(ResultState.Finished, view.Result);
        Assert.Equal("is-completed", view.Appearance.CssClass);
        Assert.Equal("is-rules-locked", EventInspection.Create(Championship, catalog, state, Championship.Event.Stages[1].Id).Appearance.CssClass);
    }

    [Fact]
    public void Invalid_round_selection_is_not_silently_treated_as_overall()
    {
        Assert.Throws<ArgumentException>(() => EventInspection.Create(Championship, catalog, career, new StageId("not-a-round")));
    }

    [Fact]
    public void Missing_round_metadata_is_not_borrowed_from_another_round()
    {
        var rounds = Championship.Event.Stages.ToArray();
        rounds[1] = rounds[1] with { RaceInfo = null };
        var node = Championship with { Event = Championship.Event with { Stages = rounds } };
        var view = EventInspection.Create(node, catalog, career, rounds[1].Id);
        Assert.Null(view.RaceInfo);
        Assert.Equal("Venue not configured", view.Venue);
    }

    [Fact]
    public void Any_number_of_rounds_keeps_overall_and_round_goal_scopes_separate()
    {
        var rounds = Enumerable.Range(1, 5).Select(i => new StageDefinition(new StageId($"round-{i}"), $"Round {i}",
            new[] { new GoalDefinition(new StableGoalId($"round-{i}-goal"), $"Finish round {i}", 2) })).ToArray();
        var node = Championship with { Event = Championship.Event with { Stages = rounds } };
        foreach (var round in rounds)
        {
            var view = EventInspection.Create(node, catalog, career, round.Id);
            Assert.Equal(2, view.TotalStars);
            Assert.Single(view.Goals);
        }
        Assert.Equal(SyntheticFixture.ChampOverall, Assert.Single(EventInspection.Create(node, catalog, career).Goals).Id);
    }

    private static async Task<string> Render<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new UiText(new UiPreferencesStore(
                Path.Combine(Path.GetTempPath(), "opencode", "event-inspection-ui-" + Guid.NewGuid().ToString("N")))))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }
}
