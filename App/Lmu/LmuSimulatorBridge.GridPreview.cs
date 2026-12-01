using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu;

public sealed partial class LmuSimulatorBridge
{
    // The caller holds the same operation lease as setup/resume/practice. This path never
    // generates a save or loads a session. All temporary menu selections are restored.
    internal async Task<LmuGridPreview> PreviewGridAsync(LmuWeekendSetupRequest request, CancellationToken ct)
    {
        static LmuGridPreview Unknown(string reason) => new(null, new Dictionary<string, int>(), reason);
        static bool Idle(JsonNode? nav) => nav?["state"]?["navigationState"]?.GetValue<string>() == "NAV_MAIN_MENU"
            && nav["state"]?["gameState"]?.GetValue<string>() == "GSTATE_SETUP"
            && nav["loadingStatus"]?["loading"]?.GetValue<bool>() == false;
        static void Require(LmuRestClient.Response response)
        {
            if (!response.IsSuccess) throw new InvalidOperationException($"LMU preview HTTP {response.StatusCode}.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var changed = false;
        string? originalSeason = null, originalTrackId = null, originalCarId = null;
        JsonObject? originalPreset = null;
        var result = Unknown("LMU grid preview is not available.");
        try
        {
            var nav = (await _rest.GetAsync("/navigation/state", token).ConfigureAwait(false)).Json();
            if (!Idle(nav)) return Unknown("Opponent count will be confirmed when LMU is idle in the main menu.");
            var seasonResponse = await _rest.PostJsonAsync("/rest/sessions/Championship/getCurrentChampTemplate", null, token).ConfigureAwait(false);
            Require(seasonResponse);
            originalSeason = seasonResponse.Json()?.GetValue<string>();
            var tracks = await _rest.GetAsync("/rest/race/track", token).ConfigureAwait(false);
            Require(tracks);
            var currentTrack = nav?["loadingStatus"]?["track"];
            originalTrackId = LmuAssets.Resolve(LmuAssets.ParseTracks(tracks.Json()),
                currentTrack?["sceneDesc"]?.GetValue<string>() ?? currentTrack?["track"]?.GetValue<string>() ?? "")?.Id;
            if (originalSeason == request.Season && originalTrackId == request.TrackAssetId)
                return await ReadGridPreviewAsync(request, token).ConfigureAwait(false);

            var presetResponse = await _rest.PostJsonAsync("/rest/sessions/SessionPresets/requestPreset", null, token).ConfigureAwait(false);
            Require(presetResponse);
            originalPreset = presetResponse.Json() as JsonObject;
            if (originalPreset is null || !HasPresetSections(originalPreset)
                || originalPreset["Grid"] is not JsonArray { Count: > 0 } originalGrid
                || originalGrid[0] is not JsonValue player || !player.TryGetValue<string>(out originalCarId)
                || string.IsNullOrEmpty(originalSeason) || string.IsNullOrEmpty(originalTrackId))
                return Unknown("LMU menu selections could not be snapshotted safely; opponent count is unconfirmed.");

            if (!Idle((await _rest.GetAsync("/navigation/state", token).ConfigureAwait(false)).Json()))
                return Unknown("LMU is busy; opponent count is unconfirmed.");
            changed = true; // An HTTP failure can still follow a game-side mutation.
            Require(await _rest.PostJsonAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate",
                new JsonObject { ["name"] = request.Season }, token).ConfigureAwait(false));
            var selectedSeason = await ReadBackSeasonAsync(request.Season!, token).ConfigureAwait(false);
            if (selectedSeason.Status != LmuCheckStatus.Verified) throw new InvalidOperationException("LMU did not confirm the preview season.");
            var availableTracks = await _rest.GetAsync("/rest/sessions/getTracksInSeries", token).ConfigureAwait(false);
            Require(availableTracks);
            var target = LmuAssets.Resolve(LmuAssets.ParseTracks(availableTracks.Json()), request.TrackAssetId)
                ?? throw new InvalidOperationException("This track is not available in the requested LMU season.");
            Require(await _rest.PostRawAsync("/rest/race/track", target.Id, token).ConfigureAwait(false));
            result = await ReadGridPreviewAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            result = Unknown("LMU could not confirm opponent count for this configuration.");
        }
        finally
        {
            if (changed)
            {
                // Restore even when the UI request was cancelled, but never touch a player race.
                using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (!Idle((await _rest.GetAsync("/navigation/state", restore.Token).ConfigureAwait(false)).Json()))
                        throw new InvalidOperationException("LMU left the menu.");
                    Require(await _rest.PostJsonAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate",
                        new JsonObject { ["name"] = originalSeason }, restore.Token).ConfigureAwait(false));
                    Require(await _rest.PostRawAsync("/rest/race/track", originalTrackId!, restore.Token).ConfigureAwait(false));
                    Require(await _rest.PostJsonAsync("/rest/garage/SetCurrentVehicle",
                        new JsonObject { ["id"] = originalCarId }, restore.Token).ConfigureAwait(false));
                    Require(await _rest.PostJsonAsync("/rest/sessions/SessionPresets/applyPreset", originalPreset, restore.Token).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    result = Unknown("LMU preview could not restore the menu selections. Please check the season, track and car in LMU.");
                }
            }
        }
        return result;
    }

    private async Task<LmuGridPreview> ReadGridPreviewAsync(LmuWeekendSetupRequest request, CancellationToken ct)
    {
        var response = await _rest.PostJsonAsync("/rest/sessions/Championship/getGrid", new JsonObject
        {
            ["fullGrid"] = request.GridMode == LmuGridMode.FullGrid,
            ["Filter"] = new JsonArray(request.GridClasses.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray())
        }, ct).ConfigureAwait(false);
        return LmuGridConfiguration.Parse(response.Json());
    }
}
