using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Lmu;

// Read-only content vocabulary sourced from the ace-career content pack
// (ace-career\Content\Simulators\LMU\seasons.json, commit 2bb5209), copied
// verbatim rather than read at runtime so the app has no dependency on the source repo. Car asset
// ids are deliberately NOT embedded here: those are discovered at runtime from the game's own
// catalogs (LmuCatalogService), because ownership varies per install and is game-reported.

/// <summary>One content season and the car classes it authorises.</summary>
public sealed record LmuSeason(string Id, IReadOnlyList<string> CarClasses);

public static class LmuSeasonContent
{
    /// <summary>Season the UI preselects when none is chosen.</summary>
    public const string DefaultSeason = "wec2025";

    /// <summary>Car class the UI preselects when none is chosen.</summary>
    public const string DefaultCarClass = "LMGT3";

    /// <summary>The game's season/champ-template vocabulary, in menu order.</summary>
    public static readonly IReadOnlyList<LmuSeason> Seasons =
    [
        new("wec2023", ["Hypercar", "GTE"]),
        new("wec2024", ["Hypercar", "LMP2", "LMGT3"]),
        new("wec2025", ["Hypercar", "LMP2", "LMGT3"]),
        new("wec2026", ["Hypercar", "LMP2", "LMGT3"]),
        new("elms2025", ["LMP2_ELMS", "LMP3", "LMGT3"]),
        new("elms2026", ["LMP2_ELMS", "LMP3", "LMGT3"]),
        new("lmutour2026", ["Hypercar", "LMP2", "LMGT3"]),
    ];

    public static bool IsKnownSeason(string? seasonId) =>
        !string.IsNullOrWhiteSpace(seasonId) && Seasons.Any(s => s.Id == seasonId);

    public static string DisplayName(string seasonId) => seasonId.StartsWith("wec", StringComparison.Ordinal)
        ? "WEC " + seasonId[3..] : seasonId.StartsWith("elms", StringComparison.Ordinal)
            ? "ELMS " + seasonId[4..] : seasonId == "lmutour2026" ? "LM-on-Tour 2026" : seasonId.ToUpperInvariant();

    public static LmuSeason? Find(string? seasonId) =>
        string.IsNullOrWhiteSpace(seasonId) ? null : Seasons.FirstOrDefault(s => s.Id == seasonId);

    /// <summary>
    /// The grid-filter class name for a car class (Hypercar→Hyper, LMGT3→GT3, …), which is what
    /// <c>getGrid</c>'s Filter wants — a different vocabulary from the car class itself.
    /// </summary>
    public static string? GridFilterName(string carClass) => carClass switch
    {
        "Hypercar" => "Hyper",
        "Hyper" => "Hyper",
        "LMP2" => "LMP2",
        "LMP2_ELMS" => "LMP2_ELMS",
        "LMP3" => "LMP3",
        "GTE" => "GTE",
        "LMGT3" => "GT3",
        "GT3" => "GT3",
        _ => null,
    };

    public static IReadOnlyList<string> GridFiltersFor(string season) => Find(season)?.CarClasses
        .Select(GridFilterName).OfType<string>().Distinct().ToArray() ?? [];

    public static string GridClassDisplayName(string filter) => filter switch
    {
        "Hyper" => "HY", "LMP2" or "LMP2_ELMS" => "P2", "LMP3" => "P3", _ => filter
    };
}
