using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Content;

public sealed class CareerContentStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "content-test-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(root, "careers.json");

    private CareerContentStore CreateStore()
    {
        if (!File.Exists(FilePath))
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(TestContentPack.SingleEvent(), CareerContentStore.JsonOptions));
        }
        return new CareerContentStore(FilePath);
    }

    [Fact]
    public void Authored_pack_retains_frozen_identity_and_readable_roundtrip()
    {
        var store = CreateStore();
        Assert.Empty(store.Error);
        Assert.Equal(OfficialCareerStore.ContentFingerprint(TestEventContent.Frozen),
            OfficialCareerStore.ContentFingerprint(store.Get(TestEventContent.EventId).Frozen));
        var pack = store.Pack;
        store.Save(pack with { Events = [pack.Events[0] with { Notes = "后半程下雨", Description = "Rain arrives later.", DescriptionZh = "后半程降雨。", X = 350 }] });
        var reloaded = CreateStore();
        Assert.Equal("后半程下雨", reloaded.Pack.Events[0].Notes);
        Assert.Equal("Rain arrives later.", reloaded.Pack.Events[0].Description);
        Assert.Equal("后半程降雨。", reloaded.Pack.Events[0].DescriptionZh);
        Assert.Equal(350, reloaded.Pack.Events[0].X);
        Assert.Contains("后半程下雨", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Round_descriptions_survive_content_clone()
    {
        var pack = TestContentPack.SingleEvent();
        var node = pack.Events[0];
        var round = new CareerContentRound("round", "Round", "Venue", node.Goals,
            Description: "Wet start.", DescriptionZh: "湿地起跑。");
        var clone = CareerContentStore.Clone(pack with { Events = [node with { Rounds = [round] }] });
        Assert.Equal("Wet start.", clone.Events[0].Rounds![0].Description);
        Assert.Equal("湿地起跑。", clone.Events[0].Rounds![0].DescriptionZh);
    }

    [Fact]
    public void Grid_mode_and_season_specific_mixed_classes_roundtrip_to_the_native_request()
    {
        var store = CreateStore();
        var seed = store.Pack.Events[0];
        var node = seed with { Execution = seed.Execution with
            { GridMode = LmuGridMode.FullGrid, GridClasses = ["Hyper", "LMP2", "GT3"] } };
        store.Save(store.Pack with { Events = [node] });
        var loaded = CreateStore();
        var request = loaded.Get(new(node.Id)).Execution.ToWeekendSetupRequest();
        Assert.Equal(LmuGridMode.FullGrid, request.GridMode);
        Assert.Equal(new[] { "Hyper", "LMP2", "GT3" }, request.GridClasses);
        Assert.DoesNotContain("participantCountExpectation", File.ReadAllText(FilePath));
        Assert.Throws<InvalidDataException>(() => loaded.Save(loaded.Pack with
            { Events = [node with { Execution = node.Execution with { GridClasses = ["GT3", "LMP3"] } }] }));
    }

    [Fact]
    public void Second_event_resolves_its_own_sessions_weather_and_ai_delta()
    {
        var store = CreateStore();
        var pack = store.Pack;
        var seed = pack.Events[0];
        var race = seed.Execution.Sessions[1];
        var second = seed with { Id = "wet-event", StageId = "wet-stage", Title = "Wet sprint", Prerequisites = [seed.Id],
            Goals = seed.Goals.Select(g => g with { Id = "wet-" + g.Id }).ToArray(),
            Execution = seed.Execution with { Ai = AiProfile.Manual(95, -4),
                Sessions = seed.Execution.Sessions.SetItem(1, race with { Length = TimeSpan.FromMinutes(12),
                    Weather = race.Weather.SetItem(4, new LmuWeatherNode(LmuSkyCover.Overcast, 80, 20)) }) } };
        store.Save(pack with { Events = [seed, second] });
        Assert.Equal(2, store.Resolve().Events.Count);
        var request = store.Get(new("wet-event")).Execution.ToWeekendSetupRequest();
        Assert.Equal(91, request.AiDifficulty);
        Assert.Equal(TimeSpan.FromMinutes(12), request.Sessions[1].Length);
        Assert.Equal(80, request.Sessions[1].Weather[4].RainChance);
        Assert.Equal(3, store.Get(new(seed.Id)).Execution.Sessions[1].Length.TotalMinutes);
    }

    [Fact]
    public void Save_requires_one_star_for_new_or_changed_goals_but_keeps_unchanged_legacy_goals()
    {
        var seed = TestContentPack.SingleEvent();
        var legacy = seed with
        {
            Events = [seed.Events[0] with
            {
                Goals = seed.Events[0].Goals.Select(goal => goal with { Stars = 2 }).ToArray()
            }]
        };
        Directory.CreateDirectory(root);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(legacy, CareerContentStore.JsonOptions));

        var store = CreateStore();
        Assert.Empty(store.Error);
        store.Save(store.Pack); // An unchanged legacy goal may keep its stored 2-star value.

        var node = store.Pack.Events[0];
        var newTwoStar = node with
        {
            Goals = [.. node.Goals, new CareerContentGoal("new-two-star", "New two star", 2, GoalPredicate.Finished())]
        };
        Assert.Throws<InvalidDataException>(() =>
            store.Save(store.Pack with { Events = [newTwoStar] }));

        var changedLegacy = node with
        {
            Goals = [node.Goals[0] with { Title = "Changed legacy title" }, .. node.Goals.Skip(1)]
        };
        Assert.Throws<InvalidDataException>(() => store.SaveDraft(
            store.Pack with { Events = [changedLegacy] }, new HashSet<EventId>()));

        var target = node with
        {
            Id = "moved-target",
            StageId = "moved-target-stage",
            Prerequisites = [node.Id],
            Goals = [node.Goals[0]]
        };
        var movedFrom = node with { Goals = node.Goals.Skip(1).ToArray() };
        Assert.Throws<InvalidDataException>(() => store.SaveDraft(
            store.Pack with { Events = [movedFrom, target] }, new HashSet<EventId>()));

        var newOneStar = node with
        {
            Goals = [.. node.Goals, new CareerContentGoal("new-one-star", "New one star", 1, GoalPredicate.Finished())]
        };
        store.Save(store.Pack with { Events = [newOneStar] });
        Assert.Contains(store.Pack.Events[0].Goals, goal => goal.Id == "new-one-star" && goal.Stars == 1);
    }

    [Fact]
    public void Save_preserves_external_edits_and_rejects_invalid_weather_and_redefined_goals()
    {
        var store = CreateStore();
        var pack = store.Pack;
        var node = pack.Events[0];
        var race = node.Execution.Sessions[1];
        var invalid = node with { Execution = node.Execution with { Sessions = node.Execution.Sessions.SetItem(1,
            race with { Weather = race.Weather.SetItem(0, race.Weather[0] with { RainChance = 101 }) }) } };
        Assert.Throws<InvalidDataException>(() => store.Save(pack with { Events = [invalid] }));
        Assert.Throws<InvalidDataException>(() => store.Save(pack with { Events = [node with {
            Goals = node.Goals.Select(g => g with { Stars = 2 }).ToArray() }] }));
        var external = File.ReadAllText(FilePath) + " ";
        File.WriteAllText(FilePath, external);
        Assert.Throws<IOException>(() => store.Save(pack));
        Assert.Equal(external, File.ReadAllText(FilePath));
        store.Reload(); store.Save(store.Pack);
    }

    [Fact]
    public void Save_does_not_recreate_content_removed_after_loading()
    {
        var store = CreateStore();
        var pack = store.Pack;
        File.Delete(FilePath);

        Assert.Throws<IOException>(() => store.Save(pack));
        Assert.False(File.Exists(FilePath));
        Assert.Equal(pack.ContentVersion, store.Pack.ContentVersion);
    }

    [Fact]
    public void Save_rejects_missing_execution_and_invalid_profile_after_deduplication()
    {
        var store = CreateStore();
        var pack = store.Pack;
        var node = pack.Events[0];
        Assert.Throws<InvalidDataException>(() =>
            store.Save(pack with { Events = [node with { Execution = null! }] }));
        Assert.Throws<InvalidDataException>(() =>
            store.Save(pack with { Events = [node with { Execution = node.Execution with { Ai = null! } }] }));
    }

    [Fact]
    public void Corrupt_json_is_not_replaced()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(FilePath, "{ broken json");
        var store = CreateStore();
        Assert.False(store.Resolve().IsConfigured);
        Assert.Equal("{ broken json", File.ReadAllText(FilePath));
        var json = JsonSerializer.Serialize(TestContentPack.SingleEvent(), CareerContentStore.JsonOptions);
        Assert.Throws<InvalidDataException>(() => CareerContentStore.Parse(json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"schemaVersion\": 1")));
    }

    [Fact]
    public void Production_store_accepts_only_the_shipped_content_version()
    {
        Directory.CreateDirectory(root);
        var unsupported = TestContentPack.SingleEvent() with { ContentVersion = "unsupported-v1" };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(unsupported, CareerContentStore.JsonOptions));
        var before = File.ReadAllText(FilePath);
        var rejected = new CareerContentStore(FilePath, enforceShippedVersion: true);
        Assert.Contains("Unsupported career content version", rejected.Error);
        Assert.False(rejected.Resolve().IsConfigured);
        Assert.Throws<InvalidDataException>(() => rejected.Save(rejected.Pack));
        Assert.Equal(before, File.ReadAllText(FilePath));

        var supported = TestContentPack.SingleEvent() with
        {
            ContentVersion = CareerContentStore.RequiredContentVersion,
            RulesVersion = CareerContentStore.RequiredRulesVersion
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(supported, CareerContentStore.JsonOptions));
        var accepted = new CareerContentStore(FilePath, enforceShippedVersion: true);
        Assert.Empty(accepted.Error);
        Assert.True(accepted.Resolve().IsConfigured);
    }

    [Fact]
    public void Connection_cells_roundtrip_without_changing_frozen_race_and_reject_nonexistent_edges()
    {
        var store = CreateStore();
        var pack = store.Pack;
        var seed = pack.Events[0];
        var next = seed with { Id = "next", StageId = "next-stage", Prerequisites = [seed.Id],
            Goals = seed.Goals.Select(g => g with { Id = "next-" + g.Id }).ToArray() };
        var originalSha = OfficialCareerStore.ContentFingerprint(next.Build(pack.ContentVersion, pack.RulesVersion).Frozen);
        next = next with { ConnectionRoutes = new() { [seed.Id] = [new(3, 2), new(5, 2)] } };
        store.Save(pack with { Events = [seed, next] });
        var reloaded = CreateStore();
        Assert.Equal([new CareerRouteCell(3, 2), new CareerRouteCell(5, 2)], reloaded.Pack.Events[1].ConnectionRoutes![seed.Id]);
        Assert.Equal(originalSha, OfficialCareerStore.ContentFingerprint(reloaded.Get(new("next")).Frozen));
        Assert.Throws<InvalidDataException>(() => store.Save(store.Pack with { Events = [seed, next with {
            ConnectionRoutes = new() { ["unconnected"] = [new(3, 2)] } }] }));
        Assert.Throws<InvalidDataException>(() => store.Save(store.Pack with { Events = [seed, next with {
            ConnectionRoutes = new() { [seed.Id] = [new(90, 2)] } }] }));
    }

    [Fact]
    public void Draft_rename_updates_edges_and_delete_rejects_referenced_nodes_then_persists()
    {
        var store = CreateStore();
        var seed = store.Pack.Events[0];
        var next = seed with { Id = "next", StageId = "next-stage", Prerequisites = [seed.Id],
            Goals = seed.Goals.Select(g => g with { Id = "next-" + g.Id }).ToArray(),
            ConnectionRoutes = new() { [seed.Id] = [new(3, 2)] } };
        var pack = store.Pack with { Events = [seed, next] };
        pack = pack.ReplaceNode(seed.Id, seed with { Id = "readable-monza" });
        Assert.Equal("readable-monza", pack.Events[1].Prerequisites[0]);
        Assert.Equal(new CareerRouteCell(3, 2), pack.Events[1].ConnectionRoutes!["readable-monza"][0]);
        Assert.Throws<InvalidDataException>(() => pack.DeleteNode("readable-monza"));
        Assert.Throws<InvalidDataException>(() => pack.ReplaceNode("next", next with { Id = "readable-monza" }));
        store.SaveDraft(pack, new HashSet<EventId>());
        store.SaveDraft(pack.DeleteNode("next"), new HashSet<EventId>());
        var reloaded = CreateStore();
        Assert.Empty(reloaded.Error);
        Assert.Equal("readable-monza", Assert.Single(reloaded.Pack.Events).Id);
        Assert.Throws<InvalidDataException>(() => reloaded.SaveDraft(
            reloaded.Pack.ReplaceNode("readable-monza", seed), new HashSet<EventId> { new("readable-monza") }));
    }

    [Fact]
    public void Championship_rounds_keep_distinct_stage_and_goal_identities()
    {
        var store = CreateStore();
        var node = store.Pack.Events[0];
        var legacyOverall = node with { Type = EventType.Championship, Rounds = [
            new("round-one", "Round 1", "Monza", node.Goals.Select(g => g with { Id = "r1-" + g.Id }).ToArray()),
            new("round-two", "Round 2", "Monza", node.Goals.Select(g => g with { Id = "r2-" + g.Id }).ToArray())] };
        // A legacy single-event template is not silently reused as series progress.
        var conversion = Assert.Throws<InvalidDataException>(() =>
            store.SaveDraft(store.Pack with { Events = [legacyOverall] }, new HashSet<EventId>()));
        Assert.Contains("ChampionshipPointsAtLeast", conversion.Message, StringComparison.Ordinal);

        node = legacyOverall with
        {
            Goals = [new("overall-points", "Score 20 championship points", 1,
                GoalPredicate.ChampionshipPointsAtLeast(20))]
        };
        store.SaveDraft(store.Pack with { Events = [node] }, new HashSet<EventId>());
        var definition = CreateStore().Get(new(node.Id)).Definition;
        Assert.Equal(EventType.Championship, definition.Type);
        Assert.Equal(2, definition.Stages.Count);
        Assert.Single(definition.OverallGoals);
        Assert.Equal(7, definition.AllGoals.Count());
    }

    [Fact]
    public void Championship_requires_two_rounds_and_a_single_event_rejects_rounds()
    {
        var store = CreateStore();
        var node = store.Pack.Events[0];
        var oneRound = node with
        {
            Type = EventType.Championship,
            Goals = [new("overall-points", "Score 20 points", 1, GoalPredicate.ChampionshipPointsAtLeast(20))],
            Rounds = [new("round-one", "Round 1", "Monza", node.Goals)]
        };
        var missing = Assert.Throws<InvalidDataException>(() =>
            store.SaveDraft(store.Pack with { Events = [oneRound] }, new HashSet<EventId>()));
        Assert.Contains("at least two", missing.Message, StringComparison.OrdinalIgnoreCase);

        var singleWithRounds = oneRound with { Type = EventType.Single };
        var wrongType = Assert.Throws<InvalidDataException>(() =>
            store.SaveDraft(store.Pack with { Events = [singleWithRounds] }, new HashSet<EventId>()));
        Assert.Contains("single event", wrongType.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
