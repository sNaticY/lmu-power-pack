using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Lmu.Practice;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Lmu;

/// <summary>Explicit maintainer command, never run while browsing or starting the app normally.</summary>
internal sealed class LmuGridPreviewCollector(LmuRestClient rest)
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathFullyQualified(args[1]))
        {
            Console.Error.WriteLine("Usage: --collect-grid-previews <absolute-output.json>");
            return 2;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var settings = new LmuSettingsStore();
            await settings.LoadAsync(cancellation.Token);
            var runs = new LmuRunStore();
            var careers = new OfficialCareerStore();
            var rest = LmuRestClient.CreateDefault();
            var bridge = new LmuSimulatorBridge(rest, () => settings.CurrentInstallDirectory);
            var coordinator = new LmuAutomationCoordinator(bridge, new LmuGameLauncher(), settings,
                runs, new LmuEvidenceStore(), startupTimeout: null, operationLockPath: null,
                operationGuard: ct => PracticeSessionGuards.CheckFormalActiveAsync(runs, careers, ct),
                operationLeaseTimeout: TimeSpan.Zero);
            var collector = new LmuGridPreviewCollector(rest);
            var document = await coordinator.WithOperationLeaseAsync(collector.CollectAsync, cancellation.Token);
            if (document.Entries.Length == 0) throw new InvalidOperationException("No opponent configurations were collected; output was not changed.");
            Directory.CreateDirectory(Path.GetDirectoryName(args[1])!);
            var temporary = args[1] + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(document, LmuGridPreviewCatalog.JsonOptions), cancellation.Token);
                File.Move(temporary, args[1], overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            Console.WriteLine($"Saved {document.Entries.Length} configurations; {document.Warnings.Length} warnings. LMU menu selections restored.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Collection failed: {ex.Message}");
            return 1;
        }
    }

    private async Task<LmuGridPreviewDocument> CollectAsync(CancellationToken ct)
    {
        var nav = await RequireIdleAsync(ct);
        var season = await ReadSeasonAsync(ct);
        var allTracks = LmuAssets.ParseTracks((await GetAsync("/rest/race/track", ct)).Json());
        var scene = nav["loadingStatus"]?["track"]?["sceneDesc"]?.GetValue<string>();
        var originalTrack = allTracks.FirstOrDefault(t => string.Equals(t.SceneDesc, scene, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Cannot identify the original menu track safely.");
        var loadingData = nav["loadingStatus"]?["loadingData"];
        if (loadingData is JsonValue value && value.TryGetValue<string>(out var embedded)) loadingData = JsonNode.Parse(embedded);
        var originalCar = loadingData?["selectedCar"]?["id"]?.GetValue<string>();
        var preset = (await PostAsync("/rest/sessions/SessionPresets/requestPreset", null, ct)).Json() as JsonObject;
        if (string.IsNullOrWhiteSpace(season) || string.IsNullOrWhiteSpace(originalCar)
            || preset?["Player"] is not JsonObject player || player["Game Options"] is not JsonObject
            || player["Race Conditions"] is not JsonObject)
            throw new InvalidOperationException("Cannot snapshot the original season, car and preset safely.");

        var entries = new List<LmuGridPreviewEntry>();
        var warnings = new List<string>();
        var build = nav["state"]?["appBuild"]?.ToString() ?? "unknown";
        var changed = false;
        try
        {
            foreach (var content in LmuSeasonContent.Seasons)
            {
                await RequireIdleAsync(ct);
                changed = true;
                await PostAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate", new JsonObject { ["name"] = content.Id }, ct);
                if (await ReadSeasonAsync(ct) != content.Id)
                {
                    warnings.Add($"Season not available: {content.Id}");
                    continue;
                }
                var tracks = LmuAssets.ParseTracks((await GetAsync("/rest/sessions/getTracksInSeries", ct)).Json())
                    .Where(t => !t.SceneDesc.Contains("SHOWROOM", StringComparison.OrdinalIgnoreCase)).DistinctBy(t => t.Id).ToArray();
                if (tracks.Length == 0) warnings.Add($"No tracks returned for {content.Id}");
                foreach (var track in tracks)
                {
                    await RequireIdleAsync(ct);
                    var selected = await rest.PostRawAsync("/rest/race/track", track.Id, ct);
                    var selectedNav = await RequireIdleAsync(ct);
                    if (!selected.IsSuccess || !string.Equals(selectedNav["loadingStatus"]?["track"]?["sceneDesc"]?.GetValue<string>(), track.SceneDesc, StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add($"Track unavailable: {content.Id}/{track.SceneDesc}");
                        continue;
                    }
                    var filters = LmuSeasonContent.GridFiltersFor(content.Id);
                    for (var mask = 1; mask < (1 << filters.Count); mask++)
                    {
                        var classes = filters.Where((_, index) => (mask & (1 << index)) != 0).ToArray();
                        foreach (var mode in Enum.GetValues<LmuGridMode>())
                        {
                            var response = await PostAsync("/rest/sessions/Championship/getGrid", new JsonObject
                            {
                                ["fullGrid"] = mode == LmuGridMode.FullGrid,
                                ["Filter"] = new JsonArray(classes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray())
                            }, ct);
                            if (response.Json() is not JsonObject body || body["grid"] is not JsonArray grid)
                            {
                                warnings.Add($"Invalid grid response: {content.Id}/{track.SceneDesc}/{mode}/{string.Join(',', classes)}");
                                continue;
                            }
                            var counts = body.Where(p => p.Key is not ("grid" or "maxVehiclesAllowed")
                                    && p.Value is JsonValue count && count.TryGetValue<int>(out _))
                                .ToDictionary(p => p.Key, p => p.Value!.GetValue<int>());
                            // Empty arrays are recorded as an observed zero, only in this display
                            // catalog. The production setup's stricter empty-grid check is unchanged.
                            entries.Add(new(content.Id, track.Id, track.SceneDesc, track.Name, classes, mode, grid.Count, counts));
                        }
                    }
                }
                Console.WriteLine($"{content.Id}: {tracks.Length} tracks; {entries.Count} configurations so far.");
            }
        }
        finally
        {
            if (changed)
            {
                // Independent timeout: cancellation still restores an idle menu. Never touch a race.
                using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await RequireIdleAsync(restore.Token);
                await PostAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate", new JsonObject { ["name"] = season }, restore.Token);
                await RequireIdleAsync(restore.Token);
                Require(await rest.PostRawAsync("/rest/race/track", originalTrack.Id, restore.Token));
                await RequireIdleAsync(restore.Token);
                await PostAsync("/rest/garage/SetCurrentVehicle", new JsonObject { ["id"] = originalCar }, restore.Token);
                await RequireIdleAsync(restore.Token);
                await PostAsync("/rest/sessions/SessionPresets/applyPreset", preset, restore.Token);
                var restoredNav = await RequireIdleAsync(restore.Token);
                var restoredData = restoredNav["loadingStatus"]?["loadingData"];
                if (restoredData is JsonValue restoredValue && restoredValue.TryGetValue<string>(out var text)) restoredData = JsonNode.Parse(text);
                if (await ReadSeasonAsync(restore.Token) != season
                    || restoredNav["loadingStatus"]?["track"]?["sceneDesc"]?.GetValue<string>() != scene
                    || !string.Equals(restoredData?["selectedCar"]?["id"]?.GetValue<string>(), originalCar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Menu restore could not be verified; output was not changed. Check LMU's menu selections.");
            }
        }
        return new(1, DateTimeOffset.UtcNow, build, entries.ToArray(), warnings.ToArray());
    }

    private async Task<JsonNode> RequireIdleAsync(CancellationToken ct)
    {
        var nav = (await GetAsync("/navigation/state", ct)).Json();
        if (nav?["state"]?["navigationState"]?.GetValue<string>() != "NAV_MAIN_MENU"
            || nav["state"]?["gameState"]?.GetValue<string>() != "GSTATE_SETUP"
            || nav["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("LMU must remain idle in its main menu during collection.");
        return nav;
    }

    private async Task<string> ReadSeasonAsync(CancellationToken ct) =>
        (await PostAsync("/rest/sessions/Championship/getCurrentChampTemplate", null, ct)).Body.Trim().Trim('"');

    private async Task<LmuRestClient.Response> GetAsync(string path, CancellationToken ct)
    {
        var response = await rest.GetAsync(path, ct); Require(response); return response;
    }

    private async Task<LmuRestClient.Response> PostAsync(string path, JsonNode? body, CancellationToken ct)
    {
        var response = await rest.PostJsonAsync(path, body, ct); Require(response); return response;
    }

    private static void Require(LmuRestClient.Response response)
    {
        if (!response.IsSuccess) throw new InvalidOperationException($"LMU HTTP {response.StatusCode}: {response.TransportError}");
    }
}
