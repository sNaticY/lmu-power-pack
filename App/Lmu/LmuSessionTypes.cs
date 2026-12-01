using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

// ---------------------------------------------------------------------------
// Local session value types for the LMU adapter.
//
// These mirror the small AceCareer.Domain.Racing value types the primary adapter
// consumed, extracted locally so the port does not drag the old career engine in.
// Numeric order is load-bearing: the bridge indexes arrays by enum value
// (RealRoadPresets / WaterDepths) and writes (int)Sky straight to LMU.
//
// Source: ace-career (commit 2bb5209)
//   src\AceCareer.Domain\Racing\WeatherSetting.cs (SkyCover)
//   src\AceCareer.Domain\Racing\RoadState.cs      (TrackRubber, StandingWater, RoadState)
//   src\AceCareer.Domain\Racing\RaceStartTime.cs  (RaceStartTime)
//   src\AceCareer.Domain\Racing\Session.cs        (WeekendSession, WeatherNode)
// No licence file in source; reuse authorised by owner.
// ---------------------------------------------------------------------------

/// <summary>LMU's own <c>Sky</c> ladder (0..10). Only the numeric value is sent to the game.</summary>
public enum LmuSkyCover
{
    Clear = 0,
    LightCloud = 1,
    PartlyCloudy = 2,
    MostlyCloudy = 3,
    Overcast = 4,
    Drizzle = 5,
    LightRain = 6,
    ModerateRain = 7,
    Rain = 8,
    HeavyRain = 9,
    Storm = 10,
}

/// <summary>LMU's own <c>RealRoad</c> enum, member for member. Indexes the six-element RealRoadPresets array.</summary>
public enum LmuTrackRubber
{
    Green = 0,
    Natural = 1,
    Light = 2,
    Medium = 3,
    Heavy = 4,
    Saturated = 5,
}

/// <summary>Standing-water steps. Indexes the four-element WaterDepths array.</summary>
public enum LmuStandingWater
{
    Dry = 0,
    Damp = 1,
    Wet = 2,
    Flooded = 3,
}

/// <summary>A session's authored time of day. Default leaves the simulator's own scheduling in place.</summary>
public enum LmuRaceStartTime
{
    Default = 0,
    Morning = 1,
    Afternoon = 2,
    Evening = 3,
    Night = 4,
}

/// <summary>One node of a session's weather curve. Ambient fields (temperature/humidity/wind) are the track's.</summary>
public sealed record LmuWeatherNode(LmuSkyCover Sky, int RainChance, int? Temperature = null);

/// <summary>The track surface a session starts on, independent of the sky above it.</summary>
public sealed record LmuRoadState(LmuTrackRubber Rubber, LmuStandingWater Water);

/// <summary>One session of a weekend that is actually happening: kind, drawn curve, surface, length, start time.</summary>
public sealed record LmuWeekendSession(
    SessionKind Kind,
    IReadOnlyList<LmuWeatherNode> Weather,
    LmuRoadState Road,
    TimeSpan Length,
    LmuRaceStartTime StartTime = LmuRaceStartTime.Default);
