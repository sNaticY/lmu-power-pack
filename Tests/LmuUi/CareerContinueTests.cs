using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Tests.Lmu.Availability;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class CareerContinueTests
{
    [Theory]
    [InlineData("NAV_MAIN_MENU", "GSTATE_SETUP", false, 123, "Idle")]
    [InlineData("NAV_EVENT", "GSTATE_DYN", false, 123, "CurrentWeekend")]
    [InlineData("NAV_EVENT", "GSTATE_DYN", false, 456, "Blocked")]
    [InlineData("NAV_EVENT", "GSTATE_DYN", false, 0, "Blocked")]
    [InlineData("NAV_EVENT", "GSTATE_DYN", true, 123, "Blocked")]
    public async Task Continue_requires_explicit_idle_menu_or_exact_loaded_native_weekend(
        string navigation, string game, bool loading, long native, string expected)
    {
        var http = new ScriptedAvailabilityHttp(new()
        {
            ["/navigation/state"] = new(200, System.Text.Json.JsonSerializer.Serialize(new
                { state = new { navigationState = navigation, gameState = game }, loadingStatus = new { loading } })),
            ["/rest/sessions/SaveLoad/getSaveJSON"] = new(200, System.Text.Json.JsonSerializer.Serialize(new { uniqueSessionID = native }))
        });
        var state = await CareerContinueLiveState.InspectAsync(http, 123, default);
        Assert.Equal(expected, state.Location.ToString());
        Assert.All(http.Calls, call => Assert.Contains(call.Path,
            new[] { "/navigation/state", "/rest/sessions/SaveLoad/getSaveJSON" }));
    }

    [Fact]
    public async Task Continue_without_LMU_only_prompts_start_and_sends_no_game_command()
    {
        var http = new ScriptedAvailabilityHttp(new()
        { ["/navigation/state"] = new(0, "", "Not connected") });
        var state = await CareerContinueLiveState.InspectAsync(http, 123, default);
        Assert.Equal(CareerContinueLocation.Blocked, state.Location);
        Assert.Contains("Start LMU", state.Reason);
        Assert.Single(http.Calls);
    }
}
