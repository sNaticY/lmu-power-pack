using System.Text.Json.Nodes;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Settlement.SaveRefresh;
using LMUPowerPack.Lmu.NativeContext;

namespace LMUPowerPack.Lmu;

public sealed partial class LmuSimulatorBridge
{
    private async Task<bool> RunOfficialWeekendHandoffAsync(LmuWeekendSetupRequest request,
        List<LmuSetupStep> steps, List<LmuSettingCheck> checks,
        Func<long, CancellationToken, Task>? persistNativeIdentity, CancellationToken ct)
    {
        if (_officialUi is null)
        {
            steps.Add(new("Official UI handoff", false, "REST/game-context loading service is not configured. Nothing was loaded."));
            return false;
        }
        LmuOfficialUiPreparation? activePreparation = null;
        try
        {
            JsonObject? configured = null;
            var configuredOnce = false;
            var preparation = await _officialUi.PrepareWeekendAsync(
                new(request.Season!, request.TrackAssetId, request.CarAssetId, request.Sessions[0].Kind), async token =>
                {
                    if (configuredOnce) throw new LmuOfficialUiException("Configuration callback was invoked more than once.");
                    configuredOnce = true;
                    if (!await SelectSeasonAsync(request, steps, checks, token)
                        || !await ApplyDefaultPresetAsync(null, "Apply season preset", steps, token, request.TrackAssetId))
                        throw new LmuOfficialUiException("Season configuration failed: " + (steps.LastOrDefault(x => !x.Ok)?.Detail ?? "unknown error"));
                    var track = await SelectTrackAsync(request, steps, checks, token);
                    if (track is null || track.SceneDesc.Length > 0
                        && !await ApplyDefaultPresetAsync(track.SceneDesc, "Apply track preset", steps, token))
                        throw new LmuOfficialUiException("Track configuration failed.");
                    if (await SelectCarAsync(request, steps, checks, token) is null)
                        throw new LmuOfficialUiException("Car configuration failed.");
                    var grid = await BuildGridAsync(request, steps, checks, token);
                    if (grid is null) throw new LmuOfficialUiException("Grid configuration failed.");
                    await SetAiDifficultyAsync(request, steps, checks, token);
                    configured = await ApplyPresetAsync(request, grid, steps, checks, token);
                    string[] requiredChecks = ["Season", "Track", "Car", "Length", "Sessions", "AI difficulty"];
                    var missingChecks = requiredChecks.Where(name =>
                        !checks.Any(x => x.Name == name && x.Status == LmuCheckStatus.Verified)).ToArray();
                    if (configured is null || missingChecks.Length > 0)
                        throw new LmuOfficialUiException("The complete configuration could not be verified: "
                            + (configured is null ? "preset unavailable; " : "")
                            + (steps.LastOrDefault(x => !x.Ok) is { } failed ? $"{failed.Name}: {failed.Detail}; " : "")
                            + string.Join("; ", checks.Where(x => x.Status != LmuCheckStatus.Verified)
                                .Select(x => $"{x.Name}: expected {x.Expected}, actual {x.Actual} ({x.Status})")) + "; "
                            + string.Join("; ", missingChecks.Select(name =>
                                checks.LastOrDefault(x => x.Name == name) is { } check
                                    ? $"{name}: expected {check.Expected}, actual {check.Actual} ({check.Status})"
                                    : $"{name}: no read-back")));
                    var baseline = await _rest.PostJsonAsync("/rest/sessions/SessionPresets/requestPreset", null, token);
                    configured = baseline.IsSuccess ? baseline.Json() as JsonObject : null;
                    if (configured is null) throw new LmuOfficialUiException("The configured preset could not be frozen.");
                }, ct);
            activePreparation = preparation;
            if (!configuredOnce || configured is null)
                throw new LmuOfficialUiException("Official UI preparation omitted configuration.");
            // The settings loader and later page navigation must not have overwritten our preset.
            var live = await _rest.PostJsonAsync("/rest/sessions/SessionPresets/requestPreset", null, ct);
            if (!live.IsSuccess || !JsonNode.DeepEquals(configured, live.Json()))
                throw new LmuOfficialUiException("The official settings preset changed before loading; nothing was started. "
                    + DescribePresetChanges(configured, live.Json()));
            var aiCheck = await ReadBackAiDifficultyAsync((int)Math.Round(request.AiDifficulty), ct);
            checks.Add(aiCheck);
            if (aiCheck.Status != LmuCheckStatus.Verified)
                throw new LmuOfficialUiException("AI difficulty changed before loading.");
            _lastNativeSessionId = await _officialUi.GenerateWeekendAsync(preparation, configured, request.AiDifficulty, persistNativeIdentity, ct);
            var receipt = await _officialUi.BeginLoadAsync(preparation, ct);
            var proof = await _officialUi.WaitForMonitorAsync(receipt, ct);
            var id = ReadNativeSessionId(proof.NativeSave);
            if (id is null || proof.ContextReceipt is null
                || proof.Source != receipt.Source
                || (_lastNativeSessionId is { } generatedId && id != generatedId)
                || LmuSaveMatcher.KindForNativeStage(proof.NativeSave["currentSession"]?.GetValue<int>()) != request.Sessions[0].Kind)
                throw new LmuOfficialUiException("The loaded monitor does not prove this weekend's native identity/session.");
            var preset = proof.NativeSave["SessionPreset"];
            if (preset is null || !JsonNode.DeepEquals(configured, preset))
                throw new LmuOfficialUiException("The loaded weekend differs from the configured preset.");
            _lastNativeSessionId = id;
            _lastNativeLoadWindow = proof.LoadWindow;
            steps.Add(new("Official UI handoff", true, proof.PlayerAlreadyDriving
                ? "Loaded weekend identity confirmed; the player is already driving."
                : "Loaded in the official monitor/garage; waiting for the player to click Start driving."));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (activePreparation is not null)
            {
                try { await _officialUi.AbortPreparationAsync(activePreparation); }
                catch (Exception cleanup) { steps.Add(new("Restore prepared context", false, cleanup.Message)); }
            }
            steps.Add(new("Official UI handoff", false, ex.Message));
            return false;
        }
        catch (OperationCanceledException)
        {
            if (activePreparation is not null)
            {
                try { await _officialUi.AbortPreparationAsync(activePreparation); }
                catch (Exception cleanup) { steps.Add(new("Restore prepared context", false, cleanup.Message)); }
            }
            throw;
        }
    }

    private static string DescribePresetChanges(JsonNode? expected, JsonNode? actual)
    {
        var changes = new List<string>();
        void Compare(JsonNode? left, JsonNode? right, string path)
        {
            if (changes.Count >= 8 || JsonNode.DeepEquals(left, right)) return;
            if (left is JsonObject a && right is JsonObject b)
            {
                foreach (var key in a.Select(x => x.Key).Union(b.Select(x => x.Key))) Compare(a[key], b[key], path + "/" + key);
            }
            else if (left is JsonArray aa && right is JsonArray bb && aa.Count == bb.Count)
            {
                for (var i = 0; i < aa.Count; i++) Compare(aa[i], bb[i], path + "/" + i);
            }
            else changes.Add(path + ": " + left?.ToJsonString() + " -> " + right?.ToJsonString());
        }
        Compare(expected, actual, "preset");
        return string.Join("; ", changes);
    }
}
