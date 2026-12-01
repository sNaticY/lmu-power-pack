using LMUPowerPack.Domain;

namespace LMUPowerPack.Telemetry;

public sealed record TelemetryBinding(string CareerId, string EventId, string AttemptId, string StageId,
    string SessionId, SessionKind Kind, string RunId, long NativeSessionId, string ContentSha256);

public sealed record TelemetryVector(double X, double Y, double Z);
public sealed record DriverTelemetry(int VehicleId, double ElapsedSeconds, int Lap, int Gear,
    double Rpm, double Throttle, double Brake, double Steering, double Clutch,
    double FuelLitres, TelemetryVector Position, TelemetryVector LocalVelocity,
    double LastImpactSeconds, double LastImpactMagnitude, bool LapInvalidated, byte TrackLimitsSteps,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TelemetryTyres? Tyres = null);

public sealed record TelemetryTyres(string FrontCompound, string RearCompound, double[] Wear);
public sealed record VehicleTelemetry(int Id, string Driver, string Vehicle, string VehicleFile, string Class,
    string DriverSteamId, bool IsPlayer, sbyte Control, int Place, int CompletedLaps, double LapDistance,
    bool InPits, bool InGarage, byte PitState, sbyte FinishStatus, byte IndividualPhase,
    bool UnderYellow, byte Flag, byte CountLapFlag, int PitStops, int Penalties,
    TelemetryVector Position, TelemetryVector LocalVelocity);

public sealed record TelemetryFrame(DateTime CapturedAtUtc, int GameVersion, int NativeSession,
    string Track, double SessionSeconds, double TrackLength, byte Phase, sbyte YellowFlag,
    bool InRealtime, float StartTime, DriverTelemetry? Player, VehicleTelemetry[] Vehicles,
    bool SessionStarted, bool SessionEnded, bool Unloaded,
    [property: System.Text.Json.Serialization.JsonIgnore] nint GameWindow);

public sealed record TelemetrySummary(int Version, string RecordingId, TelemetryBinding Binding,
    DateTime StartedAtUtc, DateTime? EndedAtUtc, string Track, int NativeSession,
    long Samples, long DrivingSamples, double FirstSessionSeconds, double LastSessionSeconds,
    bool SawStart, bool SawEnd, bool HasGaps, string State, string? Reason)
{
    public bool Complete => State == "Closed" && SawStart && SawEnd && !HasGaps && DrivingSamples > 0;
}

public sealed record TelemetryStatus(string State, string Message, nint GameWindow = 0,
    string? RecordingId = null)
{
    public static TelemetryStatus Disconnected { get; } = new("Disconnected", "POWERPACK · 未连接");
}
