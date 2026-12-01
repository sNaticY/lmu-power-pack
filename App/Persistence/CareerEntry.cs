namespace LMUPowerPack.Persistence;

/// <summary>Null on legacy careers. A named career can remain pending across restarts.</summary>
public sealed record CareerEntry(string Name, int? InitialAi = null, string? AiSource = null,
    string? BaselineVersion = null, double? PlacementLapSeconds = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int AiAdjustment { get; init; }

    public bool IsRated => InitialAi is >= 75 and <= 100;
    public int EffectiveAi(int delta) => IsRated
        ? (int)Math.Clamp((long)InitialAi!.Value + AiAdjustment + delta, 75, 100)
        : throw new InvalidOperationException("Confirm initial AI before starting a formal weekend.");

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name != Name.Trim() || Name.Length > 64
            || AiAdjustment is < -5 or > 5
            || (InitialAi is null ? AiSource is not null || BaselineVersion is not null || PlacementLapSeconds is not null || AiAdjustment != 0
                : !IsRated || AiSource is not ("Manual" or "Placement"))
            || (InitialAi is { } ai && ai + AiAdjustment is < 75 or > 100)
            || (AiSource == "Placement" && (string.IsNullOrWhiteSpace(BaselineVersion)
                || PlacementLapSeconds is not > 0 || !double.IsFinite(PlacementLapSeconds.Value)))
            || (AiSource == "Manual" && (BaselineVersion is not null || PlacementLapSeconds is not null)))
            throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput, "Invalid career name or initial AI provenance.");
    }
}
