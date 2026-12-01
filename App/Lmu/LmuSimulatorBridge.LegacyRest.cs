using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Focused-test seam for the pre-handoff REST setup chain. Production always constructs the bridge
/// with an <see cref="ILmuOfficialUiHandoff"/>, so this path is never a production fallback: it
/// exists so the preset/read-back guard tests can exercise the REST mutations directly.
/// </summary>
public sealed partial class LmuSimulatorBridge
{
    private static readonly TimeSpan LoadPollInterval = TimeSpan.FromSeconds(2);
    private const int LoadPollAttempts = 120;

    private async Task<bool> RunLegacyRestWeekendSetupAsync(LmuWeekendSetupRequest request,
        List<LmuSetupStep> steps, List<LmuSettingCheck> checks,
        Func<long, CancellationToken, Task>? persistNativeIdentity, CancellationToken cancellationToken)
    {
        if (!await SelectSeasonAsync(request, steps, checks, cancellationToken).ConfigureAwait(false))
            return false;

        if (!await ApplyDefaultPresetAsync(null, "Apply season preset", steps, cancellationToken, request.TrackAssetId).ConfigureAwait(false))
            return false;

        var track = await SelectTrackAsync(request, steps, checks, cancellationToken).ConfigureAwait(false);
        if (track is null) return false;

        if (track.SceneDesc.Length > 0
            && !await ApplyDefaultPresetAsync(track.SceneDesc, "Apply track preset", steps, cancellationToken).ConfigureAwait(false))
            return false;

        var car = await SelectCarAsync(request, steps, checks, cancellationToken).ConfigureAwait(false);
        if (car is null) return false;

        var grid = await BuildGridAsync(request, steps, checks, cancellationToken).ConfigureAwait(false);
        if (grid is null) return false;

        await SetAiDifficultyAsync(request, steps, checks, cancellationToken).ConfigureAwait(false);

        var preset = await ApplyPresetAsync(request, grid, steps, checks, cancellationToken).ConfigureAwait(false);
        if (preset is null) return false;

        var setups = await _rest.PostJsonAsync("/rest/garage/refreshSetups", null, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Refresh setups", true, $"HTTP {setups.StatusCode} (ignored either way)"));

        return await LoadWeekendAsync(preset, steps, cancellationToken, persistNativeIdentity).ConfigureAwait(false);
    }

    private async Task<bool> LoadWeekendAsync(JsonObject preset, List<LmuSetupStep> steps,
        CancellationToken cancellationToken, Func<long, CancellationToken, Task>? persistNativeIdentity)
    {
        var generated = await _rest.PostJsonAsync(
            "/rest/sessions/SaveLoad/generateSaveFileFromSessionPreset", preset, cancellationToken).ConfigureAwait(false);

        var save = generated.Json();
        if (save?["SessionPreset"] is null)
        {
            steps.Add(new LmuSetupStep("Generate save", false,
                $"HTTP {generated.StatusCode}, response has no SessionPreset key"));
            return false;
        }
        steps.Add(new LmuSetupStep("Generate save", true, $"HTTP {generated.StatusCode}"));

        _lastNativeSessionId = ReadNativeSessionId(save);
        if (_lastNativeSessionId is null)
        {
            steps.Add(new LmuSetupStep("Native weekend identity", false,
                "Generated save has no valid uniqueSessionID; nothing was loaded."));
            return false;
        }
        if (persistNativeIdentity is not null)
            await persistNativeIdentity(_lastNativeSessionId.Value, cancellationToken).ConfigureAwait(false);

        var loadStartedAt = DateTime.UtcNow;
        var loaded = await _rest.PostJsonAsync("/rest/sessions/SaveLoad/loadGame",
            new JsonObject { ["save"] = save.DeepClone() }, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Load weekend", loaded.IsSuccess, $"HTTP {loaded.StatusCode}"));
        if (!loaded.IsSuccess) return false;

        var ready = await WaitForLoadAsync(steps, cancellationToken).ConfigureAwait(false);
        if (ready) _lastNativeLoadWindow = new(loadStartedAt, DateTime.UtcNow);
        return ready;
    }

    private async Task<bool> WaitForLoadAsync(List<LmuSetupStep> steps, CancellationToken cancellationToken)
    {
        var sawLoadingStart = false;
        for (var attempt = 0; attempt < LoadPollAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await _rest.GetAsync("/navigation/state", cancellationToken).ConfigureAwait(false);
            var json = state.Json();
            var loading = json?["loadingStatus"]?["loading"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
            var gameState = json?["state"]?["gameState"]?.ToString() ?? string.Empty;

            sawLoadingStart |= loading;
            if (!loading && IsLoadedState(gameState))
            {
                steps.Add(new LmuSetupStep("Wait for load", true, sawLoadingStart
                    ? $"gameState {gameState}"
                    : $"gameState {gameState} (loading edge never observed)"));
                return true;
            }

            await Task.Delay(LoadPollInterval, cancellationToken).ConfigureAwait(false);
        }

        steps.Add(new LmuSetupStep("Wait for load", false,
            $"Still loading after {LoadPollAttempts * LoadPollInterval.TotalSeconds:0} s"));
        return false;
    }

    private static bool IsLoadedState(string gameState) =>
        gameState.Length > 0 && gameState is not ("GSTATE_SETUP" or "GSTATE_INIT");
}
