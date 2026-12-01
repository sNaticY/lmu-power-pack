using System.Collections.Immutable;

namespace LMUPowerPack.Domain;

/// <summary>
/// Fixed, authored Grand Prix points for one series round. Only the confirmed GT3 class position
/// scores; DNF scores zero. There is no pole, fastest-lap or AI-standings component, and missing
/// scoring facts stay unknown instead of being silently treated as zero.
/// </summary>
public static class ChampionshipPoints
{
    /// <summary>Top-ten points for class positions 1..10.</summary>
    public static readonly ImmutableArray<int> TopTen = [25, 18, 15, 12, 10, 8, 6, 4, 2, 1];

    /// <summary>
    /// Points earned by one settled round, or null when a finished round has no verified class
    /// position. A DNF always scores zero; a finish outside the top ten also scores zero.
    /// </summary>
    public static int? Award(bool raceFinishedNormally, int? classPosition, bool hasFinalDnf)
    {
        if (hasFinalDnf || !raceFinishedNormally) return 0;
        if (classPosition is not { } position) return null;
        if (position <= 0) return null;
        return position <= TopTen.Length ? TopTen[position - 1] : 0;
    }
}
