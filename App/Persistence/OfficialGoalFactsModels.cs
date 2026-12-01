using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Durable, presence-aware goal facts reconstructed from one verified result archive. Every
/// measurement is nullable: absence means the fact is unavailable (Unknown), never zero.
/// <see cref="Sectors"/> is always the sorted sector 1..3 set; <see cref="OfficialVerifiedGoalSector.Complete"/>
/// records whether the class minimum can be proven from complete valid-lap data.
/// </summary>
internal sealed record OfficialVerifiedGoalFacts(
    string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ClassGridPosition = null,
    ImmutableArray<OfficialVerifiedGoalSector> Sectors = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? IncidentCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReceivedPenaltyCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PitStops = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FinishFuelFraction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FinishVirtualEnergyFraction = null,
    /// <summary>Bound telemetry proof for overtake/following goals; absent means Unknown.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TelemetryGoalProof? Telemetry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ProvenRefuellingStops = null)
{
    internal static string GoalFactsVersion => "goal-facts-v1";

    /// <summary>Structural per-cell validity used before a persisted v2 receipt is trusted.</summary>
    [JsonIgnore]
    internal bool IsValid
    {
        get
        {
            if (Version != GoalFactsVersion
                || ClassGridPosition is <= 0
                 || IncidentCount is < 0 || ReceivedPenaltyCount is < 0 || PitStops is < 0
                 || ProvenRefuellingStops is < 1
                 || ProvenRefuellingStops is not null && (PitStops is null || ProvenRefuellingStops > PitStops)
                || !IsFraction(FinishFuelFraction) || !IsFraction(FinishVirtualEnergyFraction)
                || (Telemetry is not null && !TelemetryIsStructurallyValid(Telemetry))
                || Sectors.IsDefault)
                return false;
            if (Sectors.Length != 3)
                return false;
            for (var index = 0; index < Sectors.Length; index++)
            {
                var sector = Sectors[index];
                if (sector is null || sector.Sector != index + 1 || !IsTime(sector.PlayerBestSeconds)
                    || !IsTime(sector.ClassBestSeconds))
                    return false;
                if (sector.Complete && (sector.PlayerBestSeconds is null || sector.ClassBestSeconds is null))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Null-safe wrapper around the telemetry-owned structural check. The telemetry lane is still
    /// evolving, and corrupted JSON can contain nulls the DTO does not expect; those must become
    /// Unknown/corrupt facts, never a NullReferenceException escaping settlement or reload.
    /// </summary>
    internal static bool TelemetryIsStructurallyValid(TelemetryGoalProof? proof)
    {
        if (proof is null || proof.Version is null || proof.Binding is null
            || proof.ExecutionFingerprint is null || proof.RecordingId is null
            || proof.SummarySha256 is null || proof.FramesSha256 is null
            || proof.Following.IsDefault || proof.Following.Any(item => item is null))
            return false;
        try
        {
            return proof.IsStructurallyValid();
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsFraction(double? value) =>
        value is null || (double.IsFinite(value.Value) && value.Value is >= 0 and <= 1);

    private static bool IsTime(double? value) =>
        value is null || (double.IsFinite(value.Value) && value.Value > 0);
}

/// <summary>
/// One sector's observed player/class minima. <see cref="Complete"/> is false when any GT3 class,
/// valid-lap or warning ownership ambiguity makes the class minimum unprovable.
/// </summary>
internal sealed record OfficialVerifiedGoalSector(
    int Sector,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PlayerBestSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ClassBestSeconds = null,
    bool Complete = false);
