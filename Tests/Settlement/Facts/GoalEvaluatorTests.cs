using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Facts;

public sealed class GoalEvaluatorTests
{
    private static readonly StableGoalId Finish = new("finish");
    private static readonly StableGoalId Podium = new("podium");
    private static readonly GoalEvidenceReference Evidence = new(new string('A', 64), 1234);

    private static GoalDefinition FinishedGoal() =>
        new(Finish, "Finish", 1, GoalPredicate.Finished());

    private static GoalDefinition PodiumGoal(int maximum = 3) =>
        new(Podium, "Class podium", 1, GoalPredicate.ClassPositionAtMost(maximum));

    private static GoalEvaluationFacts RaceFacts(
        string? status = "Finished Normally", int? classPosition = 2, bool ready = true) =>
        new(SessionKind.Race, status, classPosition, ready, [Evidence]);

    [Fact]
    public void Finished_race_evaluates_finished_and_class_position_predicates()
    {
        var result = GoalEvaluator.Evaluate([FinishedGoal(), PodiumGoal()], RaceFacts());

        Assert.False(result.HasUnknown);
        Assert.Equal(GoalEvaluationStatus.Met, result.Goals.Single(goal => goal.GoalId == Finish).Status);
        Assert.Equal(GoalEvaluationStatus.Met, result.Goals.Single(goal => goal.GoalId == Podium).Status);
        Assert.Equal(2, result.MetGoalIds.Length);
        Assert.All(result.Goals, goal => Assert.Equal(Evidence, Assert.Single(goal.Evidence)));
    }

    [Fact]
    public void Class_position_above_the_maximum_is_not_met()
    {
        var result = GoalEvaluator.Evaluate([PodiumGoal(3)], RaceFacts(classPosition: 4));

        var goal = Assert.Single(result.Goals);
        Assert.Equal(GoalEvaluationStatus.NotMet, goal.Status);
        Assert.Equal(GoalEvaluationReason.ClassPositionAboveMaximum, goal.Reason);
    }

    [Fact]
    public void Missing_class_position_is_unknown_not_an_overall_fallback()
    {
        var result = GoalEvaluator.Evaluate([FinishedGoal(), PodiumGoal()], RaceFacts(classPosition: null));

        var podium = result.Goals.Single(goal => goal.GoalId == Podium);
        Assert.Equal(GoalEvaluationStatus.Unknown, podium.Status);
        Assert.Equal(GoalEvaluationReason.MissingClassPosition, podium.Reason);
        Assert.Equal(GoalEvaluationStatus.Met, result.Goals.Single(goal => goal.GoalId == Finish).Status);
        Assert.True(result.HasUnknown);

        var invalid = GoalEvaluator.Evaluate([PodiumGoal()], RaceFacts(classPosition: 0));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(invalid.Goals).Status);
        Assert.Equal(GoalEvaluationReason.MissingClassPosition, Assert.Single(invalid.Goals).Reason);
    }

    [Theory]
    [InlineData(SessionKind.Qualifying)]
    [InlineData(SessionKind.Race)]
    public void Qualifying_and_dnf_never_produce_met_goals(SessionKind kind)
    {
        var facts = kind == SessionKind.Qualifying
            ? new GoalEvaluationFacts(kind, "Finished Normally", 1, true, [Evidence])
            : RaceFacts(status: "DNF", classPosition: 1);
        var result = GoalEvaluator.Evaluate([FinishedGoal(), PodiumGoal()], facts);

        Assert.All(result.Goals, goal =>
        {
            Assert.Equal(GoalEvaluationStatus.NotMet, goal.Status);
            Assert.Equal(kind == SessionKind.Qualifying
                ? GoalEvaluationReason.QualifyingDoesNotAwardStars
                : GoalEvaluationReason.RaceDidNotFinish, goal.Reason);
        });
        Assert.Empty(result.MetGoalIds);
    }

    [Fact]
    public void Missing_or_unrecognized_finish_status_remains_unknown()
    {
        var missing = GoalEvaluator.Evaluate([FinishedGoal(), PodiumGoal()], RaceFacts(status: null));
        Assert.All(missing.Goals, goal =>
        {
            Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status);
            Assert.Equal(GoalEvaluationReason.MissingFinishStatus, goal.Reason);
        });

        var unrecognized = GoalEvaluator.Evaluate([FinishedGoal()], RaceFacts(status: "Engine"));
        var goalResult = Assert.Single(unrecognized.Goals);
        Assert.Equal(GoalEvaluationStatus.Unknown, goalResult.Status);
        Assert.Equal(GoalEvaluationReason.UnrecognizedFinishStatus, goalResult.Reason);
    }

    [Fact]
    public void Unsupported_versions_kinds_scopes_and_parameters_fail_closed()
    {
        var unsupported = new GoalDefinition[]
        {
            new(new StableGoalId("v2"), "v2", 1, new GoalPredicate(2, GoalPredicateKind.Finished, GoalClassScope.GT3)),
            new(new StableGoalId("kind"), "kind", 1,
                new GoalPredicate(1, (GoalPredicateKind)99, GoalClassScope.GT3)),
            new(new StableGoalId("scope"), "scope", 1,
                new GoalPredicate(1, GoalPredicateKind.ClassPositionAtMost, (GoalClassScope)99, 3)),
            new(new StableGoalId("zero"), "zero", 1, GoalPredicate.ClassPositionAtMost(0)),
            new(new StableGoalId("hundred"), "hundred", 1, GoalPredicate.ClassPositionAtMost(100)),
            new(new StableGoalId("missing-param"), "missing param", 1,
                new GoalPredicate(1, GoalPredicateKind.ClassPositionAtMost, GoalClassScope.GT3)),
            new(new StableGoalId("finish-param"), "finish param", 1,
                new GoalPredicate(1, GoalPredicateKind.Finished, GoalClassScope.GT3, 1))
        };

        var result = GoalEvaluator.Evaluate(unsupported, RaceFacts());

        Assert.All(result.Goals, goal => Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status));
        Assert.Equal(GoalEvaluationReason.UnsupportedPredicateVersion,
            result.Goals.Single(goal => goal.GoalId.Value == "v2").Reason);
        Assert.Equal(GoalEvaluationReason.UnsupportedPredicateKind,
            result.Goals.Single(goal => goal.GoalId.Value == "kind").Reason);
        Assert.Equal(GoalEvaluationReason.UnsupportedClassScope,
            result.Goals.Single(goal => goal.GoalId.Value == "scope").Reason);
        Assert.Equal(GoalEvaluationReason.InvalidClassPositionParameter,
            result.Goals.Single(goal => goal.GoalId.Value == "zero").Reason);
        Assert.Equal(GoalEvaluationReason.InvalidClassPositionParameter,
            result.Goals.Single(goal => goal.GoalId.Value == "hundred").Reason);
        Assert.Equal(GoalEvaluationReason.InvalidClassPositionParameter,
            result.Goals.Single(goal => goal.GoalId.Value == "missing-param").Reason);
        Assert.Equal(GoalEvaluationReason.InvalidClassPositionParameter,
            result.Goals.Single(goal => goal.GoalId.Value == "finish-param").Reason);
        Assert.True(result.HasUnknown);
    }

    [Fact]
    public void Legacy_goal_without_predicate_is_unknown_not_a_finish()
    {
        var result = GoalEvaluator.Evaluate([new GoalDefinition(Finish, "legacy finish")], RaceFacts());

        var goal = Assert.Single(result.Goals);
        Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status);
        Assert.Equal(GoalEvaluationReason.MissingPredicate, goal.Reason);
    }

    [Fact]
    public void Not_ready_or_unknown_session_facts_block_every_goal()
    {
        var notReady = GoalEvaluator.Evaluate([FinishedGoal(), PodiumGoal()], RaceFacts(ready: false));
        Assert.All(notReady.Goals, goal =>
        {
            Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status);
            Assert.Equal(GoalEvaluationReason.FactsNotReady, goal.Reason);
        });

        var unknownSession = GoalEvaluator.Evaluate([FinishedGoal()],
            new GoalEvaluationFacts(null, "Finished Normally", 1, true, [Evidence]));
        Assert.Equal(GoalEvaluationReason.UnknownSessionKind,
            Assert.Single(unknownSession.Goals).Reason);
    }
}
