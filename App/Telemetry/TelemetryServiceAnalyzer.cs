namespace LMUPowerPack.Telemetry;

/// <summary>
/// Consumes a binding/identity/time-validated, complete race stream. Services require a stopped
/// pit visit followed by an observed exit; garage resets and isolated tyre/fuel snapshots prove nothing.
/// Counts are lower bounds: no observed service is not proof that none occurred.
/// </summary>
internal sealed class TelemetryServiceAnalyzer
{
    private DriverTelemetry? before;
    private DriverTelemetry? previous;
    private bool racing, stopped, refuelled, changed, visitInvalid, fieldsSeen;
    private int refuels, changes, wetChanges, dryChanges;
    private bool? startedWet;

    internal void Accept(TelemetryFrame frame, VehicleTelemetry vehicle)
    {
        if (frame.Phase is not (5 or 6)) return;
        var player = frame.Player;
        if (!racing)
        {
            racing = true;
            // The first actual race sample, not a formation/grid or a later pit sample.
            if (frame.Phase == 5 && frame.InRealtime && !vehicle.InGarage && !vehicle.InPits)
                startedWet = IsWet(player?.Tyres);
        }
        if (player is null || !frame.InRealtime || vehicle.InGarage)
        {
            if (before is not null) visitInvalid = true;
            previous = null;
            return;
        }
        fieldsSeen |= ValidTyres(player.Tyres) || double.IsFinite(player.FuelLitres);
        if (vehicle.InPits && before is null)
        {
            before = previous ?? player;
            stopped = refuelled = changed = visitInvalid = false;
        }
        if (before is not null)
        {
            if (vehicle.InPits && vehicle.PitState == 3 && Speed(player) < 1)
                stopped = true;
            if (stopped && previous is not null && vehicle.InPits && Speed(player) < 1)
            {
                refuelled |= double.IsFinite(player.FuelLitres) && double.IsFinite(before.FuelLitres)
                    && player.FuelLitres - before.FuelLitres >= 0.5;
                changed |= ChangedTyres(before.Tyres, player.Tyres);
            }
            if (!vehicle.InPits)
            {
                if (stopped && !visitInvalid)
                {
                    if (refuelled) refuels++;
                    if (changed)
                    {
                        changes++;
                        if (IsWet(player.Tyres) is true) wetChanges++;
                        if (IsWet(player.Tyres) is false) dryChanges++;
                    }
                }
                before = null;
            }
        }
        previous = player;
    }

    internal TelemetryServiceProof? Proof => fieldsSeen
        ? new(refuels, changes, wetChanges, dryChanges, startedWet) : null;

    private static double Speed(DriverTelemetry p) => Math.Sqrt(p.LocalVelocity.X * p.LocalVelocity.X
        + p.LocalVelocity.Y * p.LocalVelocity.Y + p.LocalVelocity.Z * p.LocalVelocity.Z);
    private static bool ValidTyres(TelemetryTyres? t) => t?.Wear is { Length: 4 }
        && t.Wear.All(w => double.IsFinite(w) && w is >= 0 and <= 1);
    private static bool ChangedTyres(TelemetryTyres? a, TelemetryTyres? b) => ValidTyres(a) && ValidTyres(b)
        && ((!string.IsNullOrWhiteSpace(a!.FrontCompound) && !string.IsNullOrWhiteSpace(a.RearCompound)
            && !string.IsNullOrWhiteSpace(b!.FrontCompound) && !string.IsNullOrWhiteSpace(b.RearCompound)
            && a.FrontCompound != b.FrontCompound && a.RearCompound != b.RearCompound)
            || a!.Wear.Zip(b!.Wear).All(w => w.Second - w.First > 0.001));

    internal static bool? IsWet(TelemetryTyres? tyres)
    {
        static bool? Compound(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var words = name.ToLowerInvariant().Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Contains("wet") || words.Contains("rain")) return true;
            if (words.Any(w => w is "dry" or "slick" or "soft" or "medium" or "hard")) return false;
            return null; // Native compound indices/type values are not a guessed dry/wet enum.
        }
        var front = Compound(tyres?.FrontCompound);
        var rear = Compound(tyres?.RearCompound);
        return front.HasValue && front == rear ? front : null;
    }
}
