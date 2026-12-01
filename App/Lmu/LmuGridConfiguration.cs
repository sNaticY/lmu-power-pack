namespace LMUPowerPack.Lmu;

public enum LmuGridMode { SeasonPreset, FullGrid }

public static class LmuGridConfiguration
{
    // getGrid is authoritative: track capacity and mixed-class filters can change the count.
    public static LmuGridPreview Parse(System.Text.Json.Nodes.JsonNode? json)
    {
        if (json is not System.Text.Json.Nodes.JsonObject body
            || body["grid"] is not System.Text.Json.Nodes.JsonArray { Count: > 0 } grid)
            return new(null, new Dictionary<string, int>(), "LMU returned no opponents for this configuration.");
        var classes = body.Where(entry => entry.Key is not ("grid" or "maxVehiclesAllowed")
                && entry.Value is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out _))
            .ToDictionary(entry => entry.Key, entry => entry.Value!.GetValue<int>());
        return new(grid.Count, classes);
    }
}

public sealed record LmuGridPreview(int? OpponentCount, IReadOnlyDictionary<string, int> Classes, string? Reason = null);
