using LMUPowerPack.Persistence;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.SaveRefresh;
using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu.Practice;

/// <summary>
/// Read-only formal-attempt protection, rechecked under the shared live-operation lease.
/// </summary>
public static class PracticeSessionGuards
{
    public static async Task<string?> CheckFormalActiveAsync(
        LmuRunStore formalRuns, OfficialCareerStore careers, CancellationToken ct = default,
        ILmuReadOnlyHttp? live = null)
    {
        ArgumentNullException.ThrowIfNull(formalRuns);
        ArgumentNullException.ThrowIfNull(careers);

        var run = await formalRuns.LoadAsync(ct).ConfigureAwait(false);
        var all = await careers.LoadAllAsync(ct).ConfigureAwait(false);
        var activeRecords = all.Where(snapshot =>
            snapshot.ActiveBinding is not null
            || snapshot.ActiveExecution is not null
            || snapshot.Career.ActiveAttempt is not null).ToArray();
        var active = activeRecords.FirstOrDefault();
        // A parked formal weekend is not a live operation. Permit independent, memory-only
        // practice only while LMU is explicitly idle AND that weekend has recoverable saved data.
        // Repeat this guard under the live-operation lease; never close or modify the attempt.
        if (live is not null && activeRecords.Length == 1 && active is { SyntheticFixture: false, ActiveBinding: { } binding,
                ActiveExecution: { NativeSessionId: > 0, Eligibility: { } eligibility } execution }
            && (run is null || run.RunId == execution.RunId))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var response = await live.GetAsync("/navigation/state", timeout.Token).ConfigureAwait(false);
                var nav = response.IsSuccess ? JsonNode.Parse(response.Body) : null;
                if (nav?["state"]?["navigationState"]?.GetValue<string>() == "NAV_MAIN_MENU"
                    && nav?["state"]?["gameState"]?.GetValue<string>() == "GSTATE_SETUP"
                    && nav?["loadingStatus"]?["loading"]?.GetValue<bool>() == false)
                {
                    var scan = await Task.Run(() => LmuSaveScanner.Scan(eligibility.SaveRoot), ct).ConfigureAwait(false);
                    if (scan.IsComplete && OfficialFinalityService.BuildMatches(binding, execution, scan, active.Finality)
                        .Count(m => m.CanSaveProgress) == 1)
                        return null;
                    return "Save the current formal weekend in LMU before starting practice. Its recorded results will be kept.";
                }
                return "Return to LMU's main menu before starting practice. The current formal race will not be interrupted.";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return "LMU did not respond. Check the game before starting practice."; }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or HttpRequestException)
            { return "LMU's idle state could not be confirmed. Practice was not started."; }
        }
        if (run is { IsUnresolved: true })
            return "The formal weekend is still unresolved. Save it and return to LMU's main menu before starting practice.";
        return active is null
            ? null
            : $"Formal career '{active.Career.Id.Value}' has an active attempt; practice cannot start until it is resolved.";
    }
}
