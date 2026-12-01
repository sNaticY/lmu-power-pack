using System.Collections.Generic;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

// A sensible default weekend for phase-3 UI that has no weather-drawing engine yet: a clear,
// dry session. Not a weather model — just a fixed, honest default the player can accept.
public static class LmuSessionDefaults
{
    public static readonly IReadOnlyList<LmuWeatherNode> ClearCurve =
    [
        new(LmuSkyCover.Clear, 0),
        new(LmuSkyCover.Clear, 0),
        new(LmuSkyCover.Clear, 0),
        new(LmuSkyCover.Clear, 0),
        new(LmuSkyCover.Clear, 0),
    ];

    public static readonly LmuRoadState DryRoad = new(LmuTrackRubber.Natural, LmuStandingWater.Dry);

    public static LmuWeekendSession Session(SessionKind kind, TimeSpan length) =>
        new(kind, ClearCurve, DryRoad, length);
}
