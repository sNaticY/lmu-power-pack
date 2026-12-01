using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Lmu.NativeContext;

/// <summary>Official Start/Continue equivalent: REST configuration/save loading plus fixed
/// game-context initialization. No window capture, OCR, synthetic input or driving action.</summary>
public sealed class LmuRestLoadingHandoff(LmuRestClient rest, ILmuGameContextBridge context,
    Func<string> installDirectory) : ILmuOfficialUiHandoff
{
    private sealed class Prepared(Guid owner, LmuGameContextReceipt origin, SessionKind kind)
    {
        internal Guid Owner = owner;
        internal LmuGameContextReceipt Origin = origin;
        internal SessionKind Kind = kind;
        internal JsonObject? Preset, Save, Patch;
        internal bool ContextPrepared, IdentityReady, LoadSubmitted, GenerationAttempted;
        internal double? ExpectedAi;
        internal DateTime Started;
        internal DateTimeOffset Created = DateTimeOffset.UtcNow;
        internal LmuWindowSource Source(string install) => new(Origin.ProcessId, 0,
            Path.Combine(install, "Le Mans Ultimate.exe"), "Native Coherent context (not a window capture)");
    }
    private readonly ConcurrentDictionary<Guid, Prepared> _prepared = new();
    private readonly ConcurrentDictionary<Guid, Prepared> _loads = new();

    // Presentation progress only. Monitor/native identity verification still runs to completion.
    public event EventHandler<LmuOfficialUiLoadReceipt>? LoadingStarted;

    public async Task<LmuOfficialUiPreparation> PrepareWeekendAsync(LmuOfficialWeekendTarget target,
        Func<CancellationToken, Task> configureBeforeSettings, CancellationToken ct = default)
    {
        var preparation = await PrepareAsync(target.FirstSessionKind, ct).ConfigureAwait(false);
        try
        {
            await configureBeforeSettings(ct).ConfigureAwait(false);
            await EnsureIdleAsync(ct).ConfigureAwait(false);
            return preparation;
        }
        catch { _prepared.TryRemove(preparation.Token, out _); throw; }
    }

    private async Task<LmuOfficialUiPreparation> PrepareAsync(SessionKind kind, CancellationToken ct)
    {
        await EnsureIdleAsync(ct).ConfigureAwait(false);
        var observed = await ObserveReadyAsync(ct).ConfigureAwait(false);
        if (observed.Context["transactionPending"]?.GetValue<bool>() == true)
        {
            // Recover ownership before navigating: GoHome refuses a pending transaction.
            if (!Guid.TryParseExact(observed.Context["transactionOwner"]?.GetValue<string>(), "N", out var previousOwner))
                throw new LmuOfficialUiException("An unrecognised context transaction owns this game UI.");
            var restored = await context.ExecuteAsync(LmuContextCommand.Restore, previousOwner, ct: ct).ConfigureAwait(false);
            if (restored.ProcessId != observed.ProcessId || restored.ProcessStartedUtc != observed.ProcessStartedUtc
                || restored.Context["restored"]?.GetValue<bool>() != true)
                throw new LmuOfficialUiException("The previous context transaction could not be safely restored.");
            observed = restored;
        }
        if (!IsHome(observed))
        {
            var home = await context.ExecuteAsync(LmuContextCommand.GoHome, Guid.Empty, ct: ct).ConfigureAwait(false);
            if (home.ProcessId != observed.ProcessId || home.ProcessStartedUtc != observed.ProcessStartedUtc
                || home.Context["homeRequested"]?.GetValue<bool>() != true)
                throw new LmuOfficialUiException("The game did not acknowledge the return to its home page. Nothing was loaded.");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            do
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                await EnsureIdleAsync(ct).ConfigureAwait(false);
                observed = await context.ExecuteAsync(LmuContextCommand.Inspect, Guid.Empty, ct: ct).ConfigureAwait(false);
                if (IsHome(observed)) break;
            } while (DateTimeOffset.UtcNow < deadline);
            if (!IsHome(observed)) throw new LmuOfficialUiException("The native main-menu handoff did not reach the home route: "
                + observed.Context["href"]?.GetValue<string>() + ". Nothing was loaded.");
        }
        var token = Guid.NewGuid();
        var state = new Prepared(token, observed, kind);
        _prepared[token] = state;
        return new(token, LmuOfficialUiPage.MainMenu, state.Source(installDirectory()), DateTimeOffset.UtcNow);
    }

    /// <summary>Generate exactly once, and persist this response's identity BEFORE BeginLoad.</summary>
    public async Task<long> GenerateWeekendAsync(LmuOfficialUiPreparation preparation, JsonObject preset, double expectedAi,
        Func<long, CancellationToken, Task>? persistNativeIdentity, CancellationToken ct)
    {
        var state = Get(preparation);
        if (state.GenerationAttempted) throw new LmuOfficialUiException("This preparation already attempted its one native generation; no replacement identity is allowed.");
        if (!double.IsFinite(expectedAi) || expectedAi is < 75 or > 100) throw new LmuOfficialUiException("Invalid frozen AI.");
        state.ExpectedAi = expectedAi;
        state.Preset = (JsonObject)preset.DeepClone();
        await InitializeAsync(state, true, ct).ConfigureAwait(false);
        state.GenerationAttempted = true; // Even an unacknowledged generation must not be repeated.
        var generated = Require(await rest.PostJsonAsync("/rest/sessions/SaveLoad/generateSaveFileFromSessionPreset",
            state.Preset, ct).ConfigureAwait(false), "Generate save").Json() as JsonObject;
        if (generated?["uniqueSessionID"]?.GetValue<long>() is not > 0
            || generated["SessionPreset"] is not JsonObject actual || !JsonNode.DeepEquals(actual, state.Preset))
            throw new LmuOfficialUiException("The single generate response did not prove the configured preset/native identity. No load was sent.");
        state.Save = generated;
        await ConfirmAiAsync(state, generated, ct).ConfigureAwait(false);
        var id = generated["uniqueSessionID"]!.GetValue<long>();
        if (persistNativeIdentity is not null) await persistNativeIdentity(id, ct).ConfigureAwait(false);
        state.IdentityReady = true;
        return id;
    }

    public async Task<LmuOfficialUiPreparation> PrepareSaveAsync(LmuOfficialSaveTarget target, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(target.AbsolutePath, ct).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), target.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new LmuOfficialUiException("The precise confirmed save changed before preparation.");
        var decoded = LmuSaveReader.Read(bytes);
        if (!decoded.IsUsable || decoded.InnerJson is null || JsonNode.Parse(decoded.InnerJson) is not JsonObject save
            || save["uniqueSessionID"]?.GetValue<long>() != target.NativeSessionId
            || LmuSaveMatcher.KindForNativeStage(save["currentSession"]?.GetValue<int>()) != target.Kind
            || save["SessionPreset"] is not JsonObject preset
            || save["coopGameID"]?.GetValue<string>() != ""
            || save["playerVehicle"]?["drivers"]?[0]?["selectedAIStrength"]?.GetValue<double>() is not { } ai || !double.IsFinite(ai))
            throw new LmuOfficialUiException("The exact single-player save does not match its confirmed identity/session.");
        var preparation = await PrepareAsync(target.Kind, ct).ConfigureAwait(false);
        var state = Get(preparation);
        state.Save = save;
        state.Preset = (JsonObject)preset.DeepClone();
        state.Patch = new JsonObject { ["aiStrength"] = ai };
        state.ExpectedAi = ai;
        // The caller has already checked this exact source AI against the attempt's frozen AI.
        state.IdentityReady = true;
        try
        {
            await InitializeAsync(state, false, ct).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target.AbsolutePath, ct).ConfigureAwait(false))), target.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new LmuOfficialUiException("The exact save changed during initialization; nothing was loaded.");
            return preparation;
        }
        catch { await AbortPreparationAsync(preparation).ConfigureAwait(false); throw; }
    }

    private async Task InitializeAsync(Prepared state, bool newWeekend, CancellationToken ct)
    {
        await EnsureIdleAsync(ct).ConfigureAwait(false);
        Require(await rest.PostJsonAsync("/rest/garage/refreshsetups", null, ct).ConfigureAwait(false), "Refresh setups");
        // Shipped Start awaits refreshsetups itself. The separate garage UI also polls this
        // endpoint, but this LMU build returns 404 in the menu; do not invent a successful poll.
        var refresh = await rest.GetAsync("/rest/garage/isrefreshinprogress", ct).ConfigureAwait(false);
        if (refresh.StatusCode != 404)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (Require(refresh, "Read setup refresh").Json()?.GetValue<bool>() == true)
            {
                if (DateTimeOffset.UtcNow > deadline) throw new LmuOfficialUiException("Setup refresh did not finish.");
                await Task.Delay(200, ct).ConfigureAwait(false);
                refresh = await rest.GetAsync("/rest/garage/isrefreshinprogress", ct).ConfigureAwait(false);
            }
            if (refresh.Json()?.GetValue<bool>() != false) throw new LmuOfficialUiException("Setup refresh status was not explicit.");
        }
        var settings = Require(await rest.GetAsync("/rest/sessions/", ct).ConfigureAwait(false), "Read session settings").Json();
        var opponents = Require(await rest.GetAsync("/rest/sessions/opponents", ct).ConfigureAwait(false), "Read opponents").Json() as JsonArray;
        var count = settings?["SESSSET_Num_Opponents"]?["currentValue"]?.GetValue<int>();
        if (count is null || opponents is null || count > 0 && opponents.Count == 0)
            throw new LmuOfficialUiException("Official settings/opponents checks failed; no save was loaded.");
        if (newWeekend)
        {
            state.Preset!["Player"]!["Game Options"]!["Race Finish Criteria"] = 2;
            if (state.Preset["Grid"] is JsonArray {Count: 0}) state.Preset["Player"]!["Game Options"]!["Opponents"] = 0;
        }
        Require(await rest.PostJsonAsync("/rest/sessions/SessionPresets/applyPreset", state.Preset, ct).ConfigureAwait(false), "Apply final preset");
        await ConfirmPresetAsync(state, ct).ConfigureAwait(false);
        if (state.Patch is null) await ConfirmAiAsync(state, state.Save, ct).ConfigureAwait(false);
        state.ContextPrepared = true; // A lost receipt can still represent an applied mutation.
        var receipt = await context.ExecuteAsync(LmuContextCommand.Prepare, state.Owner, Details(state.Preset!), ct).ConfigureAwait(false);
        CheckProcess(state, receipt);
        if (receipt.Context["prepared"]?.GetValue<bool>() != true || receipt.Context["eventMode"]?.GetValue<string>() != "quick-race"
            || !JsonNode.DeepEquals(JsonNode.Parse(receipt.Context["serverDetails"]!.GetValue<string>()), Details(state.Preset!)))
            throw new LmuOfficialUiException("Game-context preparation did not read back the fixed event mode/loading details.");
        ct.ThrowIfCancellationRequested();
    }

    public async Task<LmuOfficialUiLoadReceipt> BeginLoadAsync(LmuOfficialUiPreparation preparation, CancellationToken ct = default)
    {
        var state = Get(preparation);
        if (!state.IdentityReady || !state.ContextPrepared || state.Save is null || state.LoadSubmitted)
            throw new LmuOfficialUiException("Loading requires a prepared context and this exact frozen save identity; no retry is automatic.");
        await EnsureIdleAsync(ct).ConfigureAwait(false);
        await ConfirmPresetAsync(state, ct).ConfigureAwait(false);
        if (state.Patch is null) await ConfirmAiAsync(state, state.Save, ct).ConfigureAwait(false);
        var committed = await context.ExecuteAsync(LmuContextCommand.Commit, state.Owner, ct: ct).ConfigureAwait(false);
        CheckProcess(state, committed);
        if (committed.Context["committed"]?.GetValue<bool>() != true) throw new LmuOfficialUiException("Context commit was not acknowledged.");
        state.ContextPrepared = false; // Rollback ownership has been released by the real UI.
        ct.ThrowIfCancellationRequested();
        var body = new JsonObject { ["save"] = state.Save.DeepClone() };
        if (state.Patch is not null) body["patch"] = state.Patch.DeepClone();
        state.LoadSubmitted = true; // A lost HTTP reply must never cause an automatic second load.
        state.Started = DateTime.UtcNow;
        Require(await rest.PostJsonAsync("/rest/sessions/SaveLoad/loadGame", body, ct).ConfigureAwait(false), "Load exact save");
        _prepared.TryRemove(preparation.Token, out _);
        _loads[preparation.Token] = state;
        return new(preparation.Token, state.Source(installDirectory()), state.Started, "REST loading only; player Drive remains manual");
    }

    public async Task<LmuOfficialUiMonitorProof> WaitForMonitorAsync(LmuOfficialUiLoadReceipt receipt, CancellationToken ct = default)
    {
        if (!_loads.TryGetValue(receipt.Token, out var state) || state.Source(installDirectory()) != receipt.Source)
            throw new LmuOfficialUiException("No exact process-bound load receipt exists.");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        var savedLoad = state.Patch is not null;
        var sawLoading = false;
        var disconnected = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var navigation = await ReadLoadingStateAsync("/navigation/state", ct).ConfigureAwait(false);
            if (!navigation.Reached)
            {
                if (++disconnected >= 3)
                    throw new LmuOfficialUiException("LMU disconnected during loading. Loading observation stopped; you can try again after restarting LMU.");
                await Task.Delay(250, ct).ConfigureAwait(false);
                continue;
            }
            disconnected = 0;
            var nav = navigation.Json();
            if (!sawLoading && navigation.IsSuccess
                && (nav?["loadingStatus"]?["loading"]?.GetValue<bool>() == true
                    || nav?["state"]?["gameState"]?.GetValue<string>() is "GSTATE_INIT" or "GSTATE_RESTART" or "GSTATE_DYN"))
            {
                sawLoading = true;
                LoadingStarted?.Invoke(this, receipt);
            }
            if (sawLoading && nav?["state"]?["navigationState"]?.GetValue<string>() == "NAV_MAIN_MENU"
                && nav["state"]?["gameState"]?.GetValue<string>() == "GSTATE_SETUP")
                throw new LmuOfficialUiException("LMU returned to the main menu instead of the monitor. Loading was not retried.");
            if (!sawLoading && DateTime.UtcNow - state.Started > TimeSpan.FromSeconds(30))
                throw new LmuOfficialUiException("The one load request produced no native loading transition. Its outcome is uncertain; no retry was sent.");
            var gameResponse = await ReadLoadingStateAsync("/rest/sessions/GetGameState", ct).ConfigureAwait(false);
            var game = gameResponse.Json();
            var playerDriving = game?["MultiStintState"]?.GetValue<string>() == "DRIVING";
            var monitorReady = IsMonitorReady(game);
            var savedPitPaused = savedLoad && IsSavedPitPaused(game);
            if (navigation.IsSuccess && nav?["loadingStatus"]?["loading"]?.GetValue<bool>() == false
                && nav["state"]?["gameState"]?.GetValue<string>() == "GSTATE_DYN"
                && ((monitorReady || savedPitPaused) && nav["state"]?["navigationState"]?.GetValue<string>() == "NAV_EVENT"
                    || playerDriving && game?["playerVehicleLoaded"]?.GetValue<bool>() == true && nav["state"]?["navigationState"]?.GetValue<string>() == "NAV_REALTIME"))
            {
                var ui = await context.ExecuteAsync(LmuContextCommand.Inspect, state.Owner, ct: ct).ConfigureAwait(false);
                CheckProcess(state, ui);
                var quickRace = ui.Context["eventMode"]?.GetValue<string>() == "quick-race";
                if (!savedLoad && !quickRace)
                    throw new LmuOfficialUiException("The loaded game lost its event mode; the UI handoff is not complete.");
                var href = ui.Context["href"]?.GetValue<string>();
                var driveAvailable = ui.Context["driveAvailable"]?.GetValue<bool>() == true;
                // A save made during a pit stop opens the pit garage with its own native pause state.
                var savedPitReady = savedPitPaused && quickRace && driveAvailable
                    && Uri.TryCreate(href, UriKind.Absolute, out var page) && page.Fragment == "#/event/menu/pit";
                if (playerDriving || savedPitReady || monitorReady && (savedLoad
                    || driveAvailable && href?.Contains("#/event/", StringComparison.Ordinal) == true))
                {
                    var saveResponse = await ReadLoadingStateAsync("/rest/sessions/SaveLoad/getSaveJSON", ct).ConfigureAwait(false);
                    if (saveResponse.StatusCode is >= 400 and < 500)
                        throw new LmuOfficialUiException($"Confirm native identity: HTTP {saveResponse.StatusCode}.");
                    if (!saveResponse.IsSuccess || saveResponse.Json() is not JsonObject save)
                    {
                        await Task.Delay(250, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (save?["uniqueSessionID"]?.GetValue<long>() != state.Save!["uniqueSessionID"]?.GetValue<long>())
                        throw new LmuOfficialUiException($"Loaded uniqueSessionID mismatch: expected {state.Save!["uniqueSessionID"]}, actual {save?["uniqueSessionID"]}.");
                    if (LmuSaveMatcher.KindForNativeStage(save?["currentSession"]?.GetValue<int>()) != state.Kind)
                        throw new LmuOfficialUiException($"Loaded session kind mismatch: expected {state.Kind}, native stage {save?["currentSession"]}.");
                    if (!(state.Patch is null ? JsonNode.DeepEquals(save?["SessionPreset"], state.Preset)
                        : SavePresetMatches(save?["SessionPreset"], state.Preset)))
                        throw new LmuOfficialUiException(state.Patch is null ? "The loaded preset differs from the generated weekend." : "The loaded track or player vehicle differs from the saved weekend.");
                    if (state.Patch is null) await ConfirmAiAsync(state, save, ct).ConfigureAwait(false);
                    var last = (await ReadLoadingStateAsync("/rest/sessions/GetGameState", ct).ConfigureAwait(false)).Json();
                    var nowDriving = last?["MultiStintState"]?.GetValue<string>() == "DRIVING";
                    if (!IsMonitorReady(last) && !(savedPitReady && IsSavedPitPaused(last))
                        && !(nowDriving && last?["playerVehicleLoaded"]?.GetValue<bool>() == true))
                    {
                        await Task.Delay(250, ct).ConfigureAwait(false);
                        continue;
                    }
                    var completed = DateTime.UtcNow;
                    _loads.TryRemove(receipt.Token, out _);
                    return new(receipt.Source, string.Empty, completed, new(state.Started, completed), save!)
                        { ContextReceipt = ui, PlayerAlreadyDriving = nowDriving };
                }
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new LmuOfficialUiException("Loading did not reach a native/context-confirmed monitor. No automatic reload or driving action was sent.");
    }

    private static bool IsMonitorReady(JsonNode? game) =>
        game?["MultiStintState"]?.GetValue<string>() == "MONITOR_MENU"
        && game["inMonitor"]?.GetValue<bool>() == true && game["playerVehicleLoaded"]?.GetValue<bool>() == true;

    private static bool IsSavedPitPaused(JsonNode? game) =>
        game?["MultiStintState"]?.GetValue<string>() == "PAUSED_AI_IN_PIT"
        && game["playerVehicleLoaded"]?.GetValue<bool>() == true;

    private async Task<LmuRestClient.Response> ReadLoadingStateAsync(string path, CancellationToken ct)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await rest.GetAsync(path, read.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(0, string.Empty, "Loading state read timed out."); }
    }

    public async Task AbortPreparationAsync(LmuOfficialUiPreparation preparation)
    {
        if (_prepared.TryRemove(preparation.Token, out var state) && state.ContextPrepared && !state.LoadSubmitted)
            await context.ExecuteAsync(LmuContextCommand.Restore, state.Owner, ct: CancellationToken.None).ConfigureAwait(false);
    }
    private Prepared Get(LmuOfficialUiPreparation preparation) =>
        _prepared.TryGetValue(preparation.Token, out var state) && DateTimeOffset.UtcNow - state.Created < TimeSpan.FromMinutes(15)
            && state.Source(installDirectory()) == preparation.Source ? state : throw new LmuOfficialUiException("Preparation is unknown, expired or belongs to another process.");
    private async Task EnsureIdleAsync(CancellationToken ct)
    {
        var nav = Require(await rest.GetAsync("/navigation/state", ct).ConfigureAwait(false), "Read navigation").Json();
        if (nav?["state"]?["navigationState"]?.GetValue<string>() != "NAV_MAIN_MENU"
            || nav["state"]?["gameState"]?.GetValue<string>() != "GSTATE_SETUP"
            || nav["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
            throw new LmuOfficialUiException("LMU is not explicitly idle in the main menu. Nothing was overwritten.");
    }
    private async Task ConfirmPresetAsync(Prepared state, CancellationToken ct)
    {
        var live = Require(await rest.PostJsonAsync("/rest/sessions/SessionPresets/requestPreset", null, ct).ConfigureAwait(false), "Read final preset").Json();
        if (!(state.Patch is null ? JsonNode.DeepEquals(live, state.Preset) : SavePresetMatches(live, state.Preset)))
            throw new LmuOfficialUiException("The frozen preset changed before loading.");
    }
    internal static bool SavePresetMatches(JsonNode? actual, JsonNode? expected)
    {
        // A saved preset is not a lossless requestPreset round trip: LMU omits
        // CUSTOMLIVERY and adds AI Driver Strength when applying the load patch.
        // The exact source file/hash and uniqueSessionID bind a resumed weekend;
        // here compare only its core track/car, not incidental settings/metadata.
        // Session kind and the real absolute AI are checked separately at monitor.
        static bool SameText(JsonNode? left, JsonNode? right)
        {
            return left is JsonValue a && a.TryGetValue<string>(out var x) && !string.IsNullOrWhiteSpace(x)
                && right is JsonValue b && b.TryGetValue<string>(out var y) && !string.IsNullOrWhiteSpace(y)
                && string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        return SameText(actual?["Player"]?["SCENE"]?["Scene Description"], expected?["Player"]?["SCENE"]?["Scene Description"])
            && SameText(actual?["Player"]?["DRIVER"]?["Vehicle"], expected?["Player"]?["DRIVER"]?["Vehicle"]);
    }
    private static bool IsHome(LmuGameContextReceipt receipt) =>
        Uri.TryCreate(receipt.Context["href"]?.GetValue<string>(), UriKind.Absolute, out var uri)
        && uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port == 6397
        && uri.AbsolutePath == "/start/index.html"
        && uri.Fragment.Split('?')[0].TrimEnd('/') == "#/main-menu/home";
    private async Task<LmuGameContextReceipt> ObserveReadyAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (true)
        {
            try { return await context.ExecuteAsync(LmuContextCommand.Inspect, Guid.Empty, ct: ct).ConfigureAwait(false); }
            catch (LmuGameContextNotReadyException) when (DateTimeOffset.UtcNow < deadline)
            { await Task.Delay(200, ct).ConfigureAwait(false); }
        }
    }
    private async Task ConfirmAiAsync(Prepared state, JsonObject? save, CancellationToken ct)
    {
        if (state.ExpectedAi is not { } expected) throw new LmuOfficialUiException("No frozen AI was supplied.");
        // In the monitor, getSaveJSON can contain only playerVehicle.slotID, not drivers.
        // Never invent missing driver facts. Cross-check them when present, and independently
        // require the real absolute simulator option (not the SESSSET_AI_Strength delta).
        if (save?["playerVehicle"]?["drivers"]?[0]?["selectedAIStrength"]?.GetValue<double>() is { } sourceAi
            && (!double.IsFinite(sourceAi) || Math.Abs(sourceAi - expected) >= 0.5))
            throw new LmuOfficialUiException("Native saved AI differs from the frozen attempt.");
        var settings = Require(await rest.GetAsync("/rest/options/settings", ct).ConfigureAwait(false), "Confirm absolute AI").Json();
        if (settings?["GAMEOPT_ai_driverstrength"]?["currentValue"]?.GetValue<double>() is not { } actual
            || !double.IsFinite(actual) || Math.Abs(actual - expected) >= 0.5)
            throw new LmuOfficialUiException("The actual absolute AI option does not match the frozen attempt.");
    }
    private static void CheckProcess(Prepared state, LmuGameContextReceipt receipt)
    {
        if (receipt.ProcessId != state.Origin.ProcessId || receipt.ProcessStartedUtc != state.Origin.ProcessStartedUtc)
            throw new LmuOfficialUiException("The game process changed during preparation/loading.");
    }
    private static LmuRestClient.Response Require(LmuRestClient.Response response, string action) => response.IsSuccess
        ? response : throw new LmuOfficialUiException($"{action}: HTTP {response.StatusCode} {response.TransportError}. No automatic retry.");
    internal static JsonObject Details(JsonObject preset)
    {
        var game = preset["Player"]?["Game Options"] as JsonObject ?? throw new LmuOfficialUiException("No game options in preset.");
        var race = preset["Player"]?["Race Conditions"] as JsonObject ?? throw new LmuOfficialUiException("No race conditions in preset.");
        var settings = new JsonObject();
        void Copy(JsonObject source, string key, JsonObject target, string name)
        { if (source.ContainsKey(key)) target[name] = source[key]?.DeepClone(); }
        Copy(game, "Damage Multiplier", settings, "damageMultiplier");
        Copy(game, "Fuel Consumption Multiplier", settings, "fuelConsumptionMultiplier");
        Copy(race, "Track Limits Points Allowed", settings, "trackLimitsPointsAllowed");
        Copy(race, "Track Limits Rules", settings, "trackLimitsRule");
        Copy(game, "Tire Wear Multiplier", settings, "tyreWearMultiplier");
        Copy(game, "Tire Warmers", settings, "tyreWarmers");
        var tires = new JsonObject();
        Copy(game, "Limited Tire Rules", tires, "limitedTireRules");
        Copy(game, "Limited Tire Rules Tires Available In Garage", tires, "availableTires");
        settings["tires"] = tires;
        return new() { ["settings"] = settings };
    }
}
