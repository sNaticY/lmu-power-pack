using System;
using System.Collections.Generic;

namespace LMUPowerPack.Domain;

/// <summary>
/// SYNTHETIC LOCAL FIXTURE — test and UI sample content only.
/// This is NOT a real calendar, does NOT claim any verified LMU route, and deliberately contains
/// NO terminal/final-chapter event. Used only to exercise eligibility, ownership, reachability,
/// star dedupe and championship stage rules with small, clearly-labelled data.
/// </summary>
public static class SyntheticFixture
{
    public const string FixtureLabel =
        "SYNTHETIC LOCAL FIXTURE (test/UI sample only). Not a real calendar; " +
        "contains no terminal/final-chapter event. Do not ship as content.";

    public static readonly EventId Rookie = new("rookie");
    public static readonly EventId Mid = new("mid");
    public static readonly EventId Advanced = new("advanced");
    public static readonly EventId Championship = new("championship");
    public static readonly EventId DlcSprint = new("dlc-sprint");
    public static readonly EventId Merge = new("merge");
    public static readonly EventId StarGate = new("star-gate");

    public static readonly StableGoalId RookieWin = new("rookie-win");
    public static readonly StableGoalId MidWin = new("mid-win");
    public static readonly StableGoalId AdvancedPodium = new("advanced-podium");
    public static readonly StableGoalId AdvancedWin = new("advanced-win");
    public static readonly StableGoalId ChampS1Win = new("champ-s1-win");
    public static readonly StableGoalId ChampS2Win = new("champ-s2-win");
    public static readonly StableGoalId ChampS3Win = new("champ-s3-win");
    public static readonly StableGoalId ChampOverall = new("champ-overall");
    public static readonly StableGoalId DlcWin = new("dlc-win");
    public static readonly StableGoalId MergeWin = new("merge-win");
    public static readonly StableGoalId StarGateWin = new("star-gate-win");

    public static Ownership FreeOwnership { get; } = Ownership.Of(
        cars: new[] { "gt3-base" },
        tracks: new[] { "sebring", "monza", "spa", "bahrain", "fuji", "sarthe" },
        seasons: new[] { "base" },
        licenses: new[] { "gt3" });

    public static Ownership DlcOwnership { get; } = Ownership.Of(
        dlc: new[] { "2024-pack-1" },
        cars: new[] { "gt3-base" },
        tracks: new[] { "sebring", "monza", "spa", "bahrain", "fuji", "sarthe", "imola" },
        seasons: new[] { "base", "2024" },
        licenses: new[] { "gt3" });

    public static ContentCatalog BuildCatalog() => new(BuildEvents());

    public static IReadOnlyList<EventDefinition> BuildEvents() => new[]
    {
        Single(Rookie, "Rookie Sprint", LicenseGrade.R, 0, Array.Empty<EventId>(), FreeReq("sebring"), Goal(RookieWin)),
        Single(Mid, "Intermediate Sprint", LicenseGrade.D, 1, new[] { Rookie }, FreeReq("monza"), Goal(MidWin)),
        Single(Advanced, "Advanced Sprint", LicenseGrade.C, 2, new[] { Mid }, FreeReq("spa"), Goal(AdvancedPodium), Goal(AdvancedWin)),
        new EventDefinition(
            Championship, "Season Championship", EventType.Championship, LicenseGrade.B, 3,
            new[] { Advanced }, FreeReq("spa", "monza", "bahrain"),
            new[]
            {
                Stage("championship-s1", "Spa Round", "Spa", 30, new GoalDefinition(ChampS1Win, "Win the Spa round")),
                Stage("championship-s2", "Monza Round", "Monza", 45, new GoalDefinition(ChampS2Win, "Win the Monza round")),
                Stage("championship-s3", "Bahrain Finale", "Bahrain", 60, new GoalDefinition(ChampS3Win, "Win the Bahrain finale"))
            },
            new[] { new GoalDefinition(ChampOverall, "Earn at least 45 championship points across all rounds") }),
        Single(DlcSprint, "DLC Sprint", LicenseGrade.D, 1, new[] { Rookie }, DlcReq("imola", "2024-pack-1"), Goal(DlcWin)),
        Single(Merge, "Merge Sprint", LicenseGrade.C, 2, new[] { Mid, DlcSprint }, FreeReq("bahrain"), Goal(MergeWin)),
        // Not a terminal/final-chapter event: a deliberately star-gated test node whose 10-star
        // threshold is unreachable from free stars alone (free pool = 9) but reachable with DLC.
        Single(StarGate, "Star-Gated Sprint", LicenseGrade.B, 10, new[] { Advanced }, FreeReq("fuji"), Goal(StarGateWin))
    };

    private static EventDefinition Single(
        EventId id, string title, LicenseGrade grade, int starsRequired,
        EventId[] prereqs, OwnershipRequirements ownership, params GoalDefinition[] goals) =>
        new(id, title, EventType.Single, grade, starsRequired, prereqs, ownership,
            new[] { new StageDefinition(new StageId(id.Value + "-s1"), title + " (single stage)", goals)
                { RaceInfo = new(string.Join(" · ", ownership.Tracks), "Single race", 20) } },
            Array.Empty<GoalDefinition>());

    private static GoalDefinition Goal(StableGoalId id, int stars = 1) => new(id, id.Value, stars);

    private static StageDefinition Stage(string id, string title, string venue, int minutes, params GoalDefinition[] goals) =>
        new(new StageId(id), title, goals) { RaceInfo = new(venue, "Championship round", minutes) };

    private static OwnershipRequirements FreeReq(params string[] tracks) => OwnershipRequirements.Of(
        cars: new[] { "gt3-base" },
        tracks: tracks,
        seasons: new[] { "base" },
        licenses: new[] { "gt3" });

    private static OwnershipRequirements DlcReq(string track, string dlc) => OwnershipRequirements.Of(
        dlc: new[] { dlc },
        cars: new[] { "gt3-base" },
        tracks: new[] { track },
        seasons: new[] { "2024" },
        licenses: new[] { "gt3" });
}
