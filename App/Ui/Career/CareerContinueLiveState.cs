using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Lmu.Availability;

namespace LMUPowerPack.App.Ui.Career;

internal enum CareerContinueLocation { Blocked, Idle, CurrentWeekend }
internal sealed record CareerContinueLiveState(CareerContinueLocation Location, string Reason, bool Unreachable = false)
{
    internal static async Task<CareerContinueLiveState> InspectAsync(ILmuReadOnlyHttp http, long expectedNativeId,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var response = await http.GetAsync("/navigation/state", timeout.Token);
            if (!response.IsSuccess)
                return response.Reached ? Blocked("LMU's current state could not be confirmed. Nothing was loaded.")
                    : new(CareerContinueLocation.Blocked,
                        "Start LMU, then click Continue weekend. The app will not launch it automatically.", Unreachable: true);
            var nav = JsonNode.Parse(response.Body);
            if (nav?["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
                return Blocked("LMU is loading or its loading state is unknown. Wait, then click Continue weekend.");
            var navigation = nav?["state"]?["navigationState"]?.GetValue<string>();
            var game = nav?["state"]?["gameState"]?.GetValue<string>();
            if (navigation == "NAV_MAIN_MENU" && game == "GSTATE_SETUP")
                return new(CareerContinueLocation.Idle, "LMU is idle in the main menu.");
            // The official event page (NAV_EVENT) and an active realtime session (NAV_REALTIME) both mean
            // the same native weekend may be loaded. Being in realtime is not treated as "ready to drive"
            // or as any confirmation that the player has started driving; it is only "same weekend loaded".
            if (navigation is not ("NAV_EVENT" or "NAV_REALTIME") || game != "GSTATE_DYN")
                return Blocked("LMU is not showing a loaded weekend. Nothing was loaded or restarted.");
            var current = await http.GetAsync("/rest/sessions/SaveLoad/getSaveJSON", timeout.Token);
            var id = current.IsSuccess ? JsonNode.Parse(current.Body)?["uniqueSessionID"]?.GetValue<long>() : null;
            if (id is null || expectedNativeId <= 0)
                return Blocked("The current LMU weekend identity could not be confirmed. Nothing was changed.");
            return id == expectedNativeId
                ? new(CareerContinueLocation.CurrentWeekend,
                    "This weekend is already loaded in LMU. Only the same native session is confirmed; LMU's official ready screen and the start of driving are not confirmed.")
                : Blocked("Another LMU weekend is loaded. Return to LMU's main menu before continuing this one; the other weekend was not changed.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Blocked("LMU did not respond in time. Nothing was loaded; check LMU and try again."); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
        { return Blocked("LMU's current weekend could not be verified. Nothing was changed."); }
    }

    private static CareerContinueLiveState Blocked(string reason) => new(CareerContinueLocation.Blocked, reason);
}
