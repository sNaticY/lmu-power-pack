using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Catalog discovery for the phase-3 selection UI. Reads the game's own season-blind catalogs and
/// returns game-reported availability only — the game's <c>owned</c>/<c>isOwned</c> flags, never a
/// Steam-verified licence. Ownership is re-verified against the game at request time; it is never
/// persisted as fact.
/// </summary>
public sealed class LmuCatalogService
{
    private readonly LmuRestClient _rest;

    public LmuCatalogService(LmuRestClient rest) => _rest = rest;

    /// <summary>All tracks from <c>GET /rest/race/track</c> (season-blind, 40-char hex ids).</summary>
    public async Task<IReadOnlyList<LmuAsset>> GetTracksAsync(CancellationToken ct = default)
    {
        var response = await _rest.GetAsync("/rest/race/track", ct).ConfigureAwait(false);
        return ApplyTrackDlcMetadata(LmuAssets.ParseTracks(response.Json()),
            Path.Combine(AppContext.BaseDirectory, "Content", "track-dlc.json"));
    }

    internal static IReadOnlyList<LmuAsset> ApplyTrackDlcMetadata(IReadOnlyList<LmuAsset> tracks, string path)
    {
        try
        {
            var metadata = JsonSerializer.Deserialize<Dictionary<string, TrackDlcInfo>>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (metadata is null) return tracks;
            return tracks.Select(track => track.DlcAppId is > 0 || !metadata.TryGetValue(track.Id, out var info)
                || info?.DlcAppId is not > 0 ? track : track with { DlcAppId = info.DlcAppId }).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return tracks;
        }
    }

    private sealed record TrackDlcInfo(int DlcAppId);

    /// <summary>All vehicles from <c>GET /rest/sessions/getAllVehicles</c> (VEH-file-style ids).</summary>
    public async Task<IReadOnlyList<LmuAsset>> GetVehiclesAsync(CancellationToken ct = default)
    {
        var response = await _rest.GetAsync("/rest/sessions/getAllVehicles", ct).ConfigureAwait(false);
        return LmuAssets.ParseVehicles(response.Json());
    }
}
