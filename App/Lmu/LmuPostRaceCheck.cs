// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuPostRaceCheck.cs
// Contract DTOs become LmuSettingCheck/LmuCheckStatus/LmuSessionExpectation; SessionKind is now
// LMUPowerPack.Domain.SessionKind. No licence file in source; reuse authorised.

using System.Globalization;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

/// <summary>
/// The second of the two verification gates: the result file reports what the game
/// <em>actually</em> ran, which is the only fully trustworthy account of it. Comparing that
/// against the request catches settings that silently failed to apply — the observed failure
/// mode where a 20-minute request runs as the preset's 30.
/// <para>
/// All checks matching means the file is <em>consistent with the request</em>, not that the
/// session is final: a save-exit produces a DNF result file and a later resumed finish writes a
/// second one, so a matching file (or a <c>FinishStatus=DNF</c>) is never treated here as
/// settlement finality. Any mismatch hands the "settle anyway" / "discard and re-run" choice back
/// to the player; finality and run identity are the caller's (phase 2) responsibility.
/// </para>
/// </summary>
public static class LmuPostRaceCheck
{
    /// <summary>
    /// Tolerance on the session length comparison. LMU reports whole minutes actually run, which
    /// can legitimately fall a minute short of the request when the flag drops mid-lap.
    /// </summary>
    private const double MinutesTolerance = 1.5;

    public static IReadOnlyList<LmuSettingCheck> Build(
        LmuResultDocument document,
        LmuSessionExpectation expectation,
        IReadOnlyCollection<string> expectedTrackNames)
        =>
        [
            CheckTrack(document, expectedTrackNames),
            CheckCar(document, expectation.CarAssetId),
            CheckSessionKind(document, expectation.Kind),
            CheckLength(document, expectation.Length),
        ];

    private static LmuSettingCheck CheckTrack(LmuResultDocument document, IReadOnlyCollection<string> expectedTrackNames)
    {
        var actual = string.IsNullOrWhiteSpace(document.TrackEvent) ? document.TrackVenue : document.TrackEvent;
        var expected = expectedTrackNames.FirstOrDefault() ?? string.Empty;

        // With no resolved name to compare against, saying "verified" would be a lie; the whole
        // point of the three-state status is that "could not check" stays distinguishable.
        if (expectedTrackNames.Count == 0)
            return new LmuSettingCheck("Track", expected, actual, LmuCheckStatus.Unverified);

        var matches = LmuResultMatcher.Matches(
            document,
            DateTime.MinValue,
            new LmuResultCriteria(document.SessionKind ?? SessionKind.Race, expectedTrackNames, CarAssetId: null, DateTime.MinValue));

        return new LmuSettingCheck("Track", expected, actual, matches ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch);
    }

    private static LmuSettingCheck CheckCar(LmuResultDocument document, string expectedCarAssetId)
    {
        var player = document.Player;
        if (player is null)
            return new LmuSettingCheck("Car", expectedCarAssetId, string.Empty, LmuCheckStatus.Unverified);

        var actualId = Path.GetFileNameWithoutExtension(player.VehFile);
        var status = string.Equals(actualId, expectedCarAssetId, StringComparison.OrdinalIgnoreCase)
            ? LmuCheckStatus.Verified
            : LmuCheckStatus.Mismatch;

        // The VEH stem is what matched, but the human-readable name is what a player can act on.
        return new LmuSettingCheck("Car", expectedCarAssetId, $"{player.VehName} ({actualId})", status);
    }

    private static LmuSettingCheck CheckSessionKind(LmuResultDocument document, SessionKind expected)
    {
        var status = document.SessionKind is null ? LmuCheckStatus.Unverified
            : document.SessionKind == expected ? LmuCheckStatus.Verified
            : LmuCheckStatus.Mismatch;

        return new LmuSettingCheck("Session", expected.ToString(), document.SessionTag, status);
    }

    private static LmuSettingCheck CheckLength(LmuResultDocument document, TimeSpan length)
    {
        var expected = length.TotalMinutes;
        var expectedText = FormatMinutes(expected);

        if (document.Minutes is not { } actual)
            return new LmuSettingCheck("Length", expectedText, string.Empty, LmuCheckStatus.Unverified);

        var status = Math.Abs(actual - expected) <= MinutesTolerance ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch;
        return new LmuSettingCheck("Length", expectedText, FormatMinutes(actual), status);
    }

    private static string FormatMinutes(double minutes) =>
        string.Create(CultureInfo.InvariantCulture, $"{minutes:0.#} min");
}
