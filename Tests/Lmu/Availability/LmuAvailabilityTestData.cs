using LMUPowerPack.Lmu.Availability;

namespace LMUPowerPack.Tests.Lmu.Availability;

internal sealed class ScriptedAvailabilityHttp : ILmuReadOnlyHttp
{
    internal Dictionary<string, LmuReadOnlyResponse> Responses { get; }

    internal List<(string Method, string Path, string? Body)> Calls { get; } = new();

    /// <summary>Optional scripted response; argument 2 is the one-based total call ordinal.</summary>
    internal Func<string, int, LmuReadOnlyResponse>? Dynamic { get; set; }

    internal ScriptedAvailabilityHttp(Dictionary<string, LmuReadOnlyResponse> responses) =>
        Responses = responses;

    public Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct)
    {
        Calls.Add(("GET", path, null));
        return Task.FromResult(Response(path));
    }

    public Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? jsonBody, CancellationToken ct)
    {
        Calls.Add(("POST", path, jsonBody));
        return Task.FromResult(Response(path));
    }

    private LmuReadOnlyResponse Response(string path)
    {
        if (Dynamic is { } dynamicResponse)
            return dynamicResponse(path, Calls.Count);
        return Responses.TryGetValue(path, out var response)
            ? response
            : new LmuReadOnlyResponse(500, "{}");
    }
}

internal static class LmuAvailabilityTestData
{
    internal const string Season = "wec2025";
    internal const string TrackId = "6c01c2bba8c97798950b12756de021f34bcf7ba9";
    internal const string OtherTrackId = "9ba9f88073a6770f399aee7ac9ed4281e8b9e166";
    internal const string CarId = "77_25_PROT3E1A7C40";

    internal const string SeasonJson = "\"wec2025\"";

    internal const string TracksJson = """
        [{"id":"6c01c2bba8c97798950b12756de021f34bcf7ba9",
          "eventName":"6 Hours of Monza","properTrackName":"Autodromo Nazionale Monza",
          "isOwned":true}]
        """;

    internal const string CarsJson = """
        [{"id":"77_25_PROT3E1A7C40","desc":"Proton Competition 2025 #77:WEC",
          "fullPathTree":"WEC 2025, GT3, Ford Mustang LMGT3","isOwned":true}]
        """;

    internal static readonly Guid RequestId = new("22222222-2222-2222-2222-222222222222");
    internal static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    internal static LmuAvailabilityRequest Request(
        string season = Season, string track = TrackId, string car = CarId) =>
        new(RequestId, season, track, car);

    internal static Dictionary<string, LmuReadOnlyResponse> ValidResponses() => new()
    {
        [LmuAvailabilityEndpoints.CurrentSeason] = new(200, SeasonJson),
        [LmuAvailabilityEndpoints.TracksInSeries] = new(200, TracksJson),
        [LmuAvailabilityEndpoints.AvailableVehicles] = new(200, CarsJson)
    };
}
