using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Facts;

public sealed class FrozenPredicateEntryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "career-facts-entry-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Entry_freezes_predicates_before_dispatch_and_persists_the_versioned_digest()
    {
        var career = new CareerId("entry-predicate-career");
        var goal = new GoalDefinition(new StableGoalId("entry-class-win"), "Class win", 2,
            GoalPredicate.ClassPositionAtMost(1));
        var definition = FactsTestData.Definition(goal);
        var store = new OfficialCareerStore(_root);
        await store.CreateAsync(career, Ownership.Empty);

        var entry = new OfficialEntryService(store, new ContentCatalog([definition]), () => FactsTestData.Now);
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(
            career, FactsTestData.Event, [SessionKind.Qualifying, SessionKind.Race], "rules-v0.5", 0));

        Assert.Equal(1, bound.Binding.Content.PredicateVersion);
        var frozenGoal = Assert.Single(Assert.Single(bound.Binding.Content.Stages).Goals);
        Assert.Equal(goal.Predicate, frozenGoal.Predicate);
        Assert.Equal([SessionKind.Qualifying, SessionKind.Race], bound.Binding.Sessions.Select(s => s.Kind));

        var reloaded = (await new OfficialCareerStore(_root).LoadAsync(career))!;
        var persisted = reloaded.ActiveBinding!;
        Assert.Equal(goal.Predicate, Assert.Single(persisted.Content.Stages[0].Goals).Predicate);
        Assert.Equal(1, persisted.Content.PredicateVersion);
        Assert.Equal(persisted.ContentSha256, OfficialCareerStore.ContentFingerprint(persisted.Content));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
