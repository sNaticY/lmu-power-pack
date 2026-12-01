using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuResultMatcherTests
{
    private static readonly DateTime Written = new(2025, 1, 22, 12, 14, 55);
    private static readonly DateTime Started = new(2025, 1, 22, 11, 54, 55);

    private static LmuResultDocument RaceDocument() =>
        LmuResultParser.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml")));

    private static LmuResultCriteria Criteria(
        SessionKind kind = SessionKind.Race,
        string? track = "8 Hours of Bahrain",
        string? car = "63_25_IRON3E8BB8AD",
        DateTime? notBefore = null) =>
        new(kind, track is null ? [] : [track], car, notBefore ?? Started);

    [Fact]
    public void MatchesTheSessionItWasWaitingFor() =>
        Assert.True(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria()));

    [Fact]
    public void RejectsFilesWrittenBeforeTheWeekendStarted() =>
        // A result sitting in the folder from a previous career session must never settle.
        Assert.False(LmuResultMatcher.Matches(
            RaceDocument(), Written, Criteria(notBefore: new DateTime(2025, 1, 23))));

    [Fact]
    public void RejectsADifferentSessionKind() =>
        Assert.False(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(kind: SessionKind.Qualifying)));

    [Fact]
    public void RejectsADifferentTrack() =>
        Assert.False(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(track: "6 Hours of Monza")));

    [Fact]
    public void RejectsADifferentCar() =>
        Assert.False(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(car: "311_ACTIONDD216F75")));

    [Fact]
    public void MatchesTrackByCircuitNameAsWellAsEventName() =>
        Assert.True(LmuResultMatcher.Matches(
            RaceDocument(), Written, Criteria(track: "Bahrain International Circuit")));

    [Fact]
    public void IgnoresPunctuationAndCaseWhenComparingTrackNames() =>
        Assert.True(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(track: "bahrain-international circuit")));

    [Fact]
    public void MatchesCarByVehFileStemIgnoringExtension()
    {
        Assert.Equal("63_25_IRON3E8BB8AD.VEH", RaceDocument().Player!.VehFile);
        Assert.True(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(car: "63_25_IRON3E8BB8AD")));
    }

    [Fact]
    public void SkipsChecksThatHaveNoExpectation() =>
        // An unresolved track id must not block collection outright.
        Assert.True(LmuResultMatcher.Matches(RaceDocument(), Written, Criteria(track: null, car: null)));
}
