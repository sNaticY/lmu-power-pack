using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Tests.Settlement.Compatibility;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Facts;

public sealed class GoalPredicatePublicationTests
{
    private static readonly StableGoalId Goal = new("goal");

    private static EventDefinition Event(params GoalDefinition[] goals) => new(
        new EventId("event"), "Predicate Event", EventType.Single, LicenseGrade.R, 0, [],
        OwnershipRequirements.None,
        [new StageDefinition(new StageId("stage"), "Round", goals)], []);

    private static ContentValidationResult Validate(
        IReadOnlyList<EventDefinition> events, ContentManifest? previous = null) =>
        ContentValidator.Validate(events, LicenseGrade.R, Ownership.Empty, previous);

    [Fact]
    public void Legacy_content_still_matches_the_compatibility_golden_and_omits_null_fields()
    {
        var frozen = FrozenOfficialEvent.Capture(
            CompatibilityFixture.Definition, CompatibilityFixture.RulesVersion);

        Assert.Null(frozen.PredicateVersion);
        Assert.All(frozen.Stages.SelectMany(stage => stage.Goals), goal => Assert.Null(goal.Predicate));
        Assert.Equal(CompatibilityFixture.ContentDigestGolden, OfficialCareerStore.ContentFingerprint(frozen));

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var frozenJson = JsonSerializer.Serialize(frozen, options);
        Assert.DoesNotContain("predicate", frozenJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("predicate",
            JsonSerializer.Serialize(new GoalDefinition(Goal, "Legacy"), options), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("predicate",
            JsonSerializer.Serialize(new GoalManifest(Goal, new EventId("e"), 1, "Legacy"), options),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Predicate_changes_move_the_frozen_content_digest()
    {
        var legacy = FrozenOfficialEvent.Capture(Event(new GoalDefinition(Goal, "Finish")), "rules-v1");
        var finished = FrozenOfficialEvent.Capture(
            Event(new GoalDefinition(Goal, "Finish", 1, GoalPredicate.Finished())), "rules-v1");
        var podium = FrozenOfficialEvent.Capture(
            Event(new GoalDefinition(Goal, "Finish", 1, GoalPredicate.ClassPositionAtMost(3))), "rules-v1");
        var win = FrozenOfficialEvent.Capture(
            Event(new GoalDefinition(Goal, "Finish", 1, GoalPredicate.ClassPositionAtMost(1))), "rules-v1");
        var versionTwo = FrozenOfficialEvent.Capture(
            Event(new GoalDefinition(Goal, "Finish", 1,
                new GoalPredicate(2, GoalPredicateKind.Finished, GoalClassScope.GT3))), "rules-v1");

        Assert.Null(legacy.PredicateVersion);
        Assert.Equal(1, finished.PredicateVersion);
        var digests = new[]
        {
            OfficialCareerStore.ContentFingerprint(legacy),
            OfficialCareerStore.ContentFingerprint(finished),
            OfficialCareerStore.ContentFingerprint(podium),
            OfficialCareerStore.ContentFingerprint(win),
            OfficialCareerStore.ContentFingerprint(versionTwo)
        };
        Assert.Equal(digests.Length, digests.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Publication_rejects_a_predicate_change_under_an_existing_stable_goal_id()
    {
        var previous = ContentManifest.Capture(
            [Event(new GoalDefinition(Goal, "Podium", 1, GoalPredicate.ClassPositionAtMost(3)))]);
        var current = new[]
        {
            Event(new GoalDefinition(Goal, "Podium", 1, GoalPredicate.ClassPositionAtMost(5)))
        };

        var result = Validate(current, previous);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, error => error.Code == "ChangedGoalPredicate");
        Assert.Contains(Goal.Value, error.Message, StringComparison.Ordinal);

        var unchanged = new[]
        {
            Event(new GoalDefinition(Goal, "Podium", 1, GoalPredicate.ClassPositionAtMost(3)))
        };
        Assert.True(Validate(unchanged, previous).IsValid);

        var legacy = ContentManifest.Capture([Event(new GoalDefinition(Goal, "Podium"))]);
        var adopted = new[] { Event(new GoalDefinition(Goal, "Podium", 1, GoalPredicate.Finished())) };
        var adoptedResult = Validate(adopted, legacy);
        Assert.Contains(adoptedResult.Errors, error => error.Code == "ChangedGoalPredicate");
    }

    [Theory]
    [MemberData(nameof(UnsupportedPredicates))]
    public void Publication_rejects_unsupported_predicate_versions_kinds_scopes_and_parameters(
        GoalPredicate predicate)
    {
        var result = Validate([Event(new GoalDefinition(Goal, "Unsupported", 1, predicate))]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Code == "UnsupportedGoalPredicate");
    }

    public static TheoryData<GoalPredicate> UnsupportedPredicates => new()
    {
        new GoalPredicate(2, GoalPredicateKind.Finished, GoalClassScope.GT3),
        new GoalPredicate(1, (GoalPredicateKind)99, GoalClassScope.GT3),
        new GoalPredicate(1, GoalPredicateKind.ClassPositionAtMost, (GoalClassScope)99, 3),
        new GoalPredicate(1, GoalPredicateKind.Finished, GoalClassScope.GT3, 1),
        new GoalPredicate(1, GoalPredicateKind.ClassPositionAtMost, GoalClassScope.GT3),
        GoalPredicate.ClassPositionAtMost(0),
        GoalPredicate.ClassPositionAtMost(100)
    };

    [Fact]
    public void New_measurement_predicates_are_publication_valid_and_parameter_changes_are_detected()
    {
        var goals = new[]
        {
            new GoalDefinition(new StableGoalId("grid"), "Grid", 1, GoalPredicate.ClassGridPositionAtMost(3)),
            new GoalDefinition(new StableGoalId("sector"), "Sector", 1, GoalPredicate.ClassFastestSector(1)),
            new GoalDefinition(new StableGoalId("any"), "Any", 1, GoalPredicate.ClassAnyFastestSector()),
            new GoalDefinition(new StableGoalId("overtakes"), "Overtakes", 1, GoalPredicate.OvertakesAtLeast(2)),
            new GoalDefinition(new StableGoalId("incidents"), "Incidents", 1, GoalPredicate.ZeroIncidents()),
            new GoalDefinition(new StableGoalId("penalties"), "Penalties", 1, GoalPredicate.ZeroReceivedPenalties()),
            new GoalDefinition(new StableGoalId("pits"), "Pits", 1, GoalPredicate.ZeroPitStops()),
            new GoalDefinition(new StableGoalId("fuel"), "Fuel", 1, GoalPredicate.FinishFuelFractionBelow(0.1)),
            new GoalDefinition(new StableGoalId("energy"), "Energy", 1,
                GoalPredicate.FinishVirtualEnergyFractionBelow(0.2)),
            new GoalDefinition(new StableGoalId("following"), "Following", 1,
                GoalPredicate.ContinuousFollowing(1.5, 10))
        };
        Assert.True(Validate([Event(goals)]).IsValid);

        var previous = ContentManifest.Capture(
            [Event(new GoalDefinition(Goal, "Sector", 1, GoalPredicate.ClassFastestSector(1)))]);
        var changed = Validate(
            [Event(new GoalDefinition(Goal, "Sector", 1, GoalPredicate.ClassFastestSector(2)))], previous);
        Assert.Contains(changed.Errors, error => error.Code == "ChangedGoalPredicate");

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(GoalPredicate.ClassGridPositionAtMost(3), options);
        Assert.DoesNotContain("sector", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overtakes", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maximum", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("minimumDuration", json, StringComparison.OrdinalIgnoreCase);

        var following = JsonSerializer.Serialize(GoalPredicate.ContinuousFollowing(1.5, 10), options);
        Assert.Contains("maximumGapSeconds", following, StringComparison.Ordinal);
        Assert.Contains("minimumDurationSeconds", following, StringComparison.Ordinal);
    }

    [Fact]
    public void Legacy_goals_remain_publication_valid_but_keep_no_predicate_version()
    {
        var result = Validate([Event(new GoalDefinition(Goal, "Legacy finish"))]);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Frozen_predicates_are_copied_before_dispatch_and_partial_mappings_are_not_legacy()
    {
        var goals = new List<GoalDefinition>
        {
            new(new StableGoalId("mapped"), "Mapped", 1, GoalPredicate.Finished()),
            new(new StableGoalId("unmapped"), "Unmapped")
        };
        var frozen = FrozenOfficialEvent.Capture(Event(goals.ToArray()), "rules-v1");
        goals.Clear();

        Assert.Equal(1, frozen.PredicateVersion);
        Assert.NotNull(frozen.Stages[0].Goals[0].Predicate);
        Assert.Null(frozen.Stages[0].Goals[1].Predicate);
    }

    [Fact]
    public void Unknown_authored_version_is_frozen_as_authored_and_fails_closed()
    {
        var goal = new GoalDefinition(Goal, "Future", 1,
            new GoalPredicate(2, GoalPredicateKind.Finished, GoalClassScope.GT3));
        var frozen = FrozenOfficialEvent.Capture(Event(goal), "rules-v1");

        Assert.Equal(2, frozen.PredicateVersion);
        Assert.Equal(2, frozen.Stages[0].Goals[0].Predicate!.Version);
        Assert.False(Validate([Event(goal)]).IsValid);

        var evaluation = GoalEvaluator.Evaluate(frozen.Stages[0].Goals,
            new GoalEvaluationFacts(SessionKind.Race, "Finished Normally", 1, true));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(evaluation.Goals).Status);
    }
}
