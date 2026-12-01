using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.CareerUi;

public sealed class CareerContentTypeConversionTests
{
    [Fact]
    public void Single_to_series_is_one_valid_change_with_independent_round_goals_and_points()
    {
        var pack = TestContentPack.SingleEvent();
        var source = pack.Events.Single();
        var series = CareerContentTypeConversion.ToSeries(source);
        var converted = pack.ReplaceNode(source.Id, series);
        CareerContentStore.Validate(converted);
        Assert.Equal(source.Id, series.Id);
        Assert.Equal(EventType.Championship, series.Type);
        Assert.Equal(new int?[] { 20, 36, 50 }, series.Goals.Select(g => g.Predicate.MinimumPoints));
        Assert.Equal(source.Goals.Select(g => g.Id), series.Goals.Select(g => g.Id));
        Assert.All(series.Goals, g => Assert.Equal(GoalPredicateKind.ChampionshipPointsAtLeast, g.Predicate.Kind));
        Assert.Equal(2, series.Rounds!.Length);
        Assert.Equal(2, series.Rounds.Select(r => r.Id).Distinct().Count());
        Assert.Equal(6, series.Rounds.SelectMany(r => r.Goals).Select(g => g.Id).Distinct().Count());
        Assert.All(series.Rounds, round =>
        {
            Assert.Equal(source.Execution, round.Execution);
            Assert.Equal(source.Dispatch, round.Dispatch);
            Assert.Equal(new[] { GoalPredicate.Finished(), GoalPredicate.ClassPositionAtMost(3), GoalPredicate.ClassPositionAtMost(1) },
                round.Goals.Select(g => g.Predicate));
        });
        Assert.Equal(EventType.Single, source.Type);
        Assert.Null(source.Rounds);
    }

    [Fact]
    public void Nonstandard_goal_count_is_not_silently_discarded()
    {
        var source = TestContentPack.SingleEvent().Events.Single();
        Assert.Throws<InvalidOperationException>(() => CareerContentTypeConversion.ToSeries(source with { Goals = [source.Goals[0]] }));
    }
}
