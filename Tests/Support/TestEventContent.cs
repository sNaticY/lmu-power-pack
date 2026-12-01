using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Tests.Support;

/// <summary>
/// Isolated single-event fixture for coordinator, settlement and practice tests. Production content
/// is always read from the user-authored careers.json; this fixture never seeds or overwrites it.
/// </summary>
public static class TestEventContent
{
    public const string ContentVersion = "test-monza-mustang-v1";
    public const string RulesVersion = "test-rules-v1";
    public const string SeasonId = "wec2025";
    public const string TrackAssetId = "6c01c2bba8c97798950b12756de021f34bcf7ba9";
    public const string CarAssetId = "77_25_PROT3E1A7C40";
    public const string CarClass = "LMGT3";

    public static readonly EventId EventId = new("test-monza-mustang-r");
    public static readonly StageId StageId = new("test-monza-mustang-r-stage");
    public static readonly StableGoalId FinishGoal = new("test-monza-mustang-finish");
    public static readonly StableGoalId PodiumGoal = new("test-monza-mustang-podium");
    public static readonly StableGoalId WinGoal = new("test-monza-mustang-win");

    public static EventDefinition Definition { get; } = CreateDefinition();
    public static FrozenOfficialEvent Frozen { get; } = FrozenOfficialEvent.Capture(Definition, RulesVersion);
    public static ExecutionProfile Execution { get; } = CreateExecution();
    public static ContentProvenance Provenance { get; } = CreateProvenance();
    public static EventContent Content { get; } = new(
        ContentVersion, RulesVersion, Definition, Frozen, Execution, Provenance,
        new ContentCatalog([Definition]));
    public static ContentCatalog Catalog => Content.Catalog;
    public static ExecutionMapping DefaultExecutionMapping { get; } = Content.ResolveExecutionMapping();

    private static EventDefinition CreateDefinition() => new(
        EventId,
        "Monza Mustang Sprint",
        EventType.Single,
        LicenseGrade.R,
        StarsRequired: 0,
        Prerequisites: [],
        OwnershipRequirements.Of(tracks: [TrackAssetId], seasons: [SeasonId]),
        [
            new StageDefinition(StageId, "Monza Sprint",
                [
                    new GoalDefinition(FinishGoal, "Finish the GT3 race", 1, GoalPredicate.Finished()),
                    new GoalDefinition(PodiumGoal, "GT3 class podium", 1, GoalPredicate.ClassPositionAtMost(3)),
                    new GoalDefinition(WinGoal, "GT3 class win", 1, GoalPredicate.ClassPositionAtMost(1))
                ])
            {
                RaceInfo = new StageRaceInfo("Autodromo Nazionale Monza", "Qualifying + Race", 3)
            }
        ],
        []);

    private static ExecutionProfile CreateExecution()
    {
        var clearDryWeather = ImmutableArray.Create(
            new LmuWeatherNode(LmuSkyCover.Clear, 0),
            new LmuWeatherNode(LmuSkyCover.Clear, 0),
            new LmuWeatherNode(LmuSkyCover.Clear, 0),
            new LmuWeatherNode(LmuSkyCover.Clear, 0),
            new LmuWeatherNode(LmuSkyCover.Clear, 0));
        var dryRoad = new LmuRoadState(LmuTrackRubber.Natural, LmuStandingWater.Dry);

        return new ExecutionProfile(
            SeasonId,
            TrackAssetId,
            CarAssetId,
            CarClass,
            ["GT3"],
            ParticipantCountExpectation: 0,
            new AiProfile(AiSource.Manual, 95, 0, 95, 75, 97),
            [
                new SessionProfile(SessionKind.Qualifying, TimeSpan.FromMinutes(5),
                    clearDryWeather, dryRoad, LmuRaceStartTime.Afternoon),
                new SessionProfile(SessionKind.Race, TimeSpan.FromMinutes(3),
                    clearDryWeather, dryRoad, LmuRaceStartTime.Afternoon)
            ],
            WearMultiplier: 1,
            new TrackLayoutProfile("monza-gp", 11,
                "manual-review:monza-gp-11-turns", "monza-gp-layout-v1"));
    }

    private static ContentProvenance CreateProvenance() => new(
        "Isolated test fixture",
        [
            new ContentAssetEvidence(ContentAssetKind.Season, SeasonId, "WEC 2025", "test fixture"),
            new ContentAssetEvidence(ContentAssetKind.Track, TrackAssetId, "Autodromo Nazionale Monza", "test fixture"),
            new ContentAssetEvidence(ContentAssetKind.Car, CarAssetId, "Ford Mustang LMGT3", "test fixture")
        ],
        [],
        []);
}

/// <summary>Test-only content source for the isolated single-event fixture.</summary>
public sealed class TestContentSource : IOfficialEventContentSource
{
    public static readonly TestContentSource Instance = new();

    public OfficialContentAvailability Resolve() => new(true, false, "Isolated test content", TestEventContent.Catalog);
    public EventContent? Find(EventId id) => id == TestEventContent.EventId ? TestEventContent.Content : null;
    public EventContent? First => TestEventContent.Content;
}

/// <summary>Test-only career pack; never written to production content paths.</summary>
public static class TestContentPack
{
    public static CareerContentPack SingleEvent() => new(
        1, TestEventContent.ContentVersion, TestEventContent.RulesVersion,
        [
            new CareerContentNode(
                TestEventContent.EventId.Value,
                TestEventContent.Definition.Title,
                "Autodromo Nazionale Monza",
                90, 205, "",
                LicenseGrade.R, 0, [],
                TestEventContent.StageId.Value,
                "Monza Sprint",
                TestEventContent.Definition.AllGoals.Select(goal =>
                    new CareerContentGoal(goal.Id.Value, goal.Title, goal.Stars, goal.Predicate!)).ToArray(),
                TestEventContent.Execution)
        ]);
}
