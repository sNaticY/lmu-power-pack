using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Settlement.Content;

/// <summary>Persisted provenance of a career's initial AI.</summary>
public enum AiSource
{
    Manual,
    Placement
}

/// <summary>
/// Explicit AI provenance. The effective value is clamped to the product range; the event delta is
/// recorded separately so a manual 95 can never be presented as a rating-run match result.
/// </summary>
public sealed record AiProfile(
    AiSource Source,
    int InitialValue,
    int EventDelta,
    int EffectiveValue,
    int Minimum,
    int Maximum)
{
    public const int ProductMinimum = 75;
    public const int ProductMaximum = 100;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int CareerAdjustment { get; init; }

    public static AiProfile Manual(int initialValue, int eventDelta, int careerAdjustment = 0)
    {
        var effective = (int)Math.Clamp((long)initialValue + careerAdjustment + eventDelta, ProductMinimum, ProductMaximum);
        return new(AiSource.Manual, initialValue, eventDelta, effective,
            ProductMinimum, ProductMaximum) { CareerAdjustment = careerAdjustment };
    }

    public bool IsConsistent =>
        Enum.IsDefined(Source)
        && Minimum == ProductMinimum
        // Frozen pre-expansion profiles keep their original range and fingerprint.
        && Maximum is 97 or ProductMaximum
        && InitialValue >= Minimum && InitialValue <= Maximum
        && CareerAdjustment is >= -5 and <= 5
        && InitialValue + CareerAdjustment >= Minimum && InitialValue + CareerAdjustment <= Maximum
        && EffectiveValue == Math.Clamp((long)InitialValue + CareerAdjustment + EventDelta, Minimum, Maximum);
}

public sealed record SessionProfile(
    SessionKind Kind,
    TimeSpan Length,
    ImmutableArray<LmuWeatherNode> Weather,
    LmuRoadState Road,
    LmuRaceStartTime StartTime);

/// <summary>
/// Manually reviewed layout mapping. <see cref="RequiredTrackData"/> stays null here because the
/// exact XML TrackData path observed on one machine is not a portable asset identity; settlement
/// must supply and exact-match the observed TrackData separately.
/// </summary>
public sealed record TrackLayoutProfile(
    string LayoutKey,
    int TurnCount,
    string Source,
    string RulesVersion,
    string? RequiredTrackData = null);

/// <summary>
/// Complete authored execution profile for one event. It is frozen from the authored content, not
/// read from current global LMU settings, so an event cannot be overridden by preferences.
/// </summary>
public sealed record ExecutionProfile(
    string Season,
    string TrackAssetId,
    string CarAssetId,
    string CarClass,
    ImmutableArray<string> GridClasses,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int ParticipantCountExpectation,
    AiProfile Ai,
    ImmutableArray<SessionProfile> Sessions,
    int WearMultiplier,
    TrackLayoutProfile Layout,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    LmuGridMode GridMode = LmuGridMode.SeasonPreset)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LmuRaceRules? Rules { get; init; }

    public LmuWeekendSetupRequest ToWeekendSetupRequest() => new(
        Season,
        TrackAssetId,
        CarAssetId,
        CarClass,
        GridClasses.ToArray(),
        ParticipantCountExpectation,
        Ai.EffectiveValue,
        Sessions.Select(session => new LmuWeekendSession(
            session.Kind, session.Weather, session.Road, session.Length, session.StartTime)).ToArray(),
        WearMultiplier, GridMode) { Rules = Rules };
}
