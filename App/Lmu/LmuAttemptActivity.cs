using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Lmu.Availability;

namespace LMUPowerPack.Lmu;

public sealed record LmuAttemptActivity(bool ThisAttemptActive, bool OtherSessionActive, string Reason)
{
    public bool IsIdle { get; init; }
}

public interface ILmuAttemptActivity
{
    Task<LmuAttemptActivity> ObserveAsync(long? expectedNativeId, CancellationToken ct);
    Task<LmuAttemptActivity> ObserveAsync(long? expectedNativeId, LmuWeekendSetupRequest? expectedSetup, CancellationToken ct) =>
        ObserveAsync(expectedNativeId, ct);
}

/// <summary>Read-only protection for a player's running session. A stale RACE1 menu token or
/// unavailable REST endpoint is not a permanent lock on local career records.</summary>
public sealed class LmuAttemptActivityObserver(ILmuReadOnlyHttp http) : ILmuAttemptActivity
{
    public static readonly ILmuAttemptActivity Default = new LmuAttemptActivityObserver(
        new LmuReadOnlyRest(LmuRestClient.CreateDefault()));

    public async Task<LmuAttemptActivity> ObserveAsync(long? expectedNativeId, CancellationToken ct)
        => await ObserveAsync(expectedNativeId, null, ct).ConfigureAwait(false);

    public async Task<LmuAttemptActivity> ObserveAsync(long? expectedNativeId, LmuWeekendSetupRequest? expectedSetup, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await ObserveCoreAsync(expectedNativeId, expectedSetup, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(false, false, "Live state is unavailable. Only local records can be closed; loading another weekend still requires LMU's idle check."); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
        { return new(false, false, "Live state could not be read. Closing local records sends no LMU command; loading another weekend still requires LMU's idle check."); }
    }

    private async Task<LmuAttemptActivity> ObserveCoreAsync(long? expectedNativeId, LmuWeekendSetupRequest? expectedSetup, CancellationToken ct)
    {
        static bool? Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var value) ? value : null;
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;
        static JsonNode? Parse(LmuReadOnlyResponse response)
        {
            if (!response.IsSuccess) return null;
            try { return JsonNode.Parse(response.Body); }
            catch (JsonException) { return null; }
        }
        var nav = Parse(await http.GetAsync("/navigation/state", ct).ConfigureAwait(false));
        if (Flag(nav?["loadingStatus"]?["loading"]) == false
            && Text(nav?["state"]?["navigationState"]) == "NAV_MAIN_MENU"
            && Text(nav?["state"]?["gameState"]) == "GSTATE_SETUP")
            return new(false, false, "LMU is idle in the main menu.") { IsIdle = true };

        var game = Parse(await http.GetAsync("/rest/sessions/GetGameState", ct).ConfigureAwait(false));
        // LMU can retain inControlOfVehicle=true after returning to the post-race garage.
        // Actual realtime/cooldown driving is protected; a CHECKERED garage is not a lock.
        var driving = Flag(game?["inControlOfVehicle"]) == true
            && Text(nav?["state"]?["navigationState"]) != "NAV_EVENT";
        var finished = Flag(game?["raceFinished"]) == true
            || Text(nav?["state"]?["gamePhase"]) == "CHECKERED";
        var active = Flag(nav?["loadingStatus"]?["loading"]) == true || driving
            || Text(nav?["state"]?["gameState"]) is "GSTATE_INIT" or "GSTATE_RESTART"
            || (Text(nav?["state"]?["gameState"]) == "GSTATE_DYN"
                && Text(nav?["state"]?["navigationState"]) != "NAV_MAIN_MENU" && !finished);
        if (!active)
            return new(false, false, "No active driving was confirmed. Closing local records does not send any LMU command.");

        var save = Parse(await http.GetAsync("/rest/sessions/SaveLoad/getSaveJSON", ct).ConfigureAwait(false));
        var observed = save?["uniqueSessionID"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : (long?)null;
        if (expectedNativeId is { } expected && observed is { } other && other != expected)
            return new(false, true, "Another LMU weekend is active. Its driving will not be interrupted; return to the main menu before loading a new one.");
        if (expectedNativeId is null && expectedSetup is not null)
        {
            var options = save?["SessionPreset"]?["Player"]?["Game Options"];
            foreach (var session in expectedSetup.Sessions)
            {
                var key = session.Kind == Domain.SessionKind.Qualifying ? "qualifying length"
                    : session.Kind == Domain.SessionKind.Practice ? "practice length" : "Race Time";
                if (options?[key] is JsonValue minutes && minutes.TryGetValue<double>(out var actual)
                    && actual != Math.Round(session.Length.TotalMinutes))
                    return new(false, true, "LMU is running a different session configuration. The old local reservation can be closed, but this driving will not be interrupted.");
            }
        }
        return new(true, false, "This LMU session is still running or loading. Finish or exit it in LMU before closing this attempt.");
    }
}
