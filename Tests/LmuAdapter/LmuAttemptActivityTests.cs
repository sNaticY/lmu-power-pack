using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuAttemptActivityTests
{
    [Fact]
    public async Task MissingLegacyIdDoesNotLockAnOldAttemptToAnObviouslyDifferentWeekend()
    {
        var expected = new LmuWeekendSetupRequest("wec2025", "track", "car", "GT3", ["GT3"], 20, 95,
            [LmuSessionDefaults.Session(LMUPowerPack.Domain.SessionKind.Qualifying, TimeSpan.FromMinutes(5)),
             LmuSessionDefaults.Session(LMUPowerPack.Domain.SessionKind.Race, TimeSpan.FromMinutes(10))]);
        var observer = new LmuAttemptActivityObserver(new ReadOnlyState("other-configuration"));
        var different = await observer.ObserveAsync(null, expected, CancellationToken.None);
        Assert.False(different.ThisAttemptActive);
        Assert.True(different.OtherSessionActive);
        Assert.True((await observer.ObserveAsync(123, expected, CancellationToken.None)).ThisAttemptActive);
    }

    [Theory]
    [InlineData("menu-stale-race", false, false)]
    [InlineData("driving", true, false)]
    [InlineData("other-weekend", false, true)]
    [InlineData("finished-garage", false, false)]
    [InlineData("cooldown-driving", true, false)]
    [InlineData("offline", false, false)]
    [InlineData("loading", true, false)]
    public async Task OnlyAnActuallyActiveSessionProtectsTheReservation(string scenario, bool same, bool other)
    {
        var activity = await new LmuAttemptActivityObserver(new ReadOnlyState(scenario)).ObserveAsync(123, CancellationToken.None);
        Assert.Equal(same, activity.ThisAttemptActive);
        Assert.Equal(other, activity.OtherSessionActive);
    }

    private sealed class ReadOnlyState(string scenario) : ILmuReadOnlyHttp
    {
        public Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? body, CancellationToken ct) =>
            throw new InvalidOperationException("Activity inspection must not POST anything.");

        public Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct)
        {
            if (scenario == "offline") return Task.FromResult(new LmuReadOnlyResponse(0, "", "not running"));
            var nav = scenario switch
            {
                "menu-stale-race" => """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_MAIN_MENU","gameState":"GSTATE_SETUP","gameSession":"RACE1"}}""",
                "finished-garage" => """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_EVENT","gameState":"GSTATE_DYN","gamePhase":"CHECKERED"}}""",
                "cooldown-driving" => """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_REALTIME","gameState":"GSTATE_DYN","gamePhase":"CHECKERED"}}""",
                "loading" => """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_EVENT","gameState":"GSTATE_INIT"}}""",
                _ => """{"loadingStatus":{"loading":false},"state":{"navigationState":"NAV_REALTIME","gameState":"GSTATE_DYN","gamePhase":"GREEN"}}"""
            };
            var game = scenario is "driving" or "other-weekend" or "other-configuration" or "finished-garage" or "cooldown-driving"
                ? """{"inControlOfVehicle":true,"raceFinished":false}"""
                : """{"inControlOfVehicle":false,"raceFinished":true}""";
            return Task.FromResult(new LmuReadOnlyResponse(200, path switch
            {
                "/navigation/state" => nav,
                "/rest/sessions/GetGameState" => game,
                "/rest/sessions/SaveLoad/getSaveJSON" => scenario == "other-configuration"
                    ? """{"uniqueSessionID":123,"SessionPreset":{"Player":{"Game Options":{"qualifying length":2,"Race Time":10}}}}"""
                    : scenario == "other-weekend" ? """{"uniqueSessionID":456}""" : """{"uniqueSessionID":123}""",
                _ => throw new InvalidOperationException("Unexpected endpoint")
            }));
        }
    }
}
