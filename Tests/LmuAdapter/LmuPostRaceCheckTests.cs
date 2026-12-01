using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuPostRaceCheckTests
{
    private static LmuResultDocument RaceDocument() =>
        LmuResultParser.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml")));

    private static LmuSessionExpectation Expectation(TimeSpan? length = null) =>
        new(SessionKind.Race,
            TrackAssetId: "bahrain-hex-id",
            CarAssetId: "63_25_IRON3E8BB8AD",
            Length: length ?? TimeSpan.FromMinutes(10),
            NotBefore: new DateTime(2025, 1, 22, 11, 54, 55));

    private static IReadOnlyList<LmuSettingCheck> Build(
        TimeSpan? length = null,
        string[]? trackNames = null,
        LmuResultDocument? document = null) =>
        LmuPostRaceCheck.Build(
            document ?? RaceDocument(),
            Expectation(length),
            trackNames ?? ["8 Hours of Bahrain"]);

    private static LmuSettingCheck Named(IReadOnlyList<LmuSettingCheck> checks, string name) =>
        checks.Single(c => c.Name == name);

    [Fact]
    public void EverythingMatchingVerifiesAcrossTheBoard() =>
        Assert.All(Build(), check => Assert.Equal(LmuCheckStatus.Verified, check.Status));

    [Fact]
    public void FlagsALengthTheGameDidNotHonour()
    {
        // The exact observed failure: 20 minutes requested, the preset's own length runs instead.
        var checks = Build(TimeSpan.FromMinutes(20));

        var length = Named(checks, "Length");
        Assert.Equal(LmuCheckStatus.Mismatch, length.Status);
        Assert.Equal("20 min", length.Expected);
        Assert.Equal("10 min", length.Actual);
    }

    [Fact]
    public void AcceptsALengthShortByLessThanAFullMinute() =>
        // The flag drops mid-lap, so a 10-minute race can report 9.
        Assert.Equal(LmuCheckStatus.Verified,
            Named(Build(TimeSpan.FromMinutes(11)), "Length").Status);

    [Fact]
    public void FlagsTheWrongTrack() =>
        Assert.Equal(LmuCheckStatus.Mismatch, Named(Build(trackNames: ["6 Hours of Monza"]), "Track").Status);

    [Fact]
    public void ReportsUnverifiedRatherThanVerifiedWhenTheTrackNameIsUnknown() =>
        Assert.Equal(LmuCheckStatus.Unverified, Named(Build(trackNames: []), "Track").Status);

    [Fact]
    public void FlagsTheWrongCar()
    {
        var document = RaceDocument();
        var wrongCar = document with { Player = document.Player! with { VehFile = "311_ACTIONDD216F75.VEH" } };

        var check = Named(Build(document: wrongCar), "Car");
        Assert.Equal(LmuCheckStatus.Mismatch, check.Status);
        Assert.Contains("311_ACTIONDD216F75", check.Actual);
    }

    [Fact]
    public void FlagsAnUnrecognisedSessionTagAsUnverified()
    {
        var document = RaceDocument() with { SessionKind = null, SessionTag = "SomethingNew" };

        var check = Named(Build(document: document), "Session");
        Assert.Equal(LmuCheckStatus.Unverified, check.Status);
        Assert.Equal("SomethingNew", check.Actual);
    }
}
