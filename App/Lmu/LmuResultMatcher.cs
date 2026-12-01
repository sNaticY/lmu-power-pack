// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuResultMatcher.cs
// SessionKind is now LMUPowerPack.Domain.SessionKind. No licence file in source; reuse authorised.

using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Which result file belongs to the session we are waiting for.
/// <para>
/// The track is matched by <em>name</em>, not by the hex asset id used to select it: the result
/// XML never carries the id. The bridge resolves id → names from the REST track list (which has
/// both) and passes the candidates in, so this stays pure.
/// </para>
/// </summary>
/// <param name="NotBefore">
/// Files last written before this are from earlier sessions. This is the guard that keeps a
/// previous weekend — or an unrelated race the player ran mid-career — from settling.
/// </param>
/// <param name="TrackNames">Any of the game's names for the requested track (venue, event, short).</param>
/// <param name="CarAssetId">The VEH-file-stem id, or null to skip the car check.</param>
public sealed record LmuResultCriteria(
    SessionKind Kind,
    IReadOnlyCollection<string> TrackNames,
    string? CarAssetId,
    DateTime NotBefore,
    DateTime? MinimumHeaderTimestamp = null);

public static class LmuResultMatcher
{
    /// <summary>
    /// Whether <paramref name="document"/>, last written at <paramref name="fileWrittenAt"/>,
    /// is the session being waited for. A non-match is silently ignored and waiting continues,
    /// so this errs toward rejecting rather than settling the wrong race.
    /// </summary>
    public static bool Matches(LmuResultDocument document, DateTime fileWrittenAt, LmuResultCriteria criteria)
    {
        if (fileWrittenAt < criteria.NotBefore) return false;
        if (criteria.MinimumHeaderTimestamp is { } minimum && document.Timestamp < minimum) return false;
        if (document.SessionKind != criteria.Kind) return false;
        if (document.Player is not { } player) return false;

        if (!MatchesTrack(document, criteria.TrackNames)) return false;

        return criteria.CarAssetId is not { } carId || MatchesCar(player, carId);
    }

    /// <summary>
    /// LMU spells the same track two ways in one file — <c>TrackVenue</c> is the circuit
    /// ("Circuit de Spa-Francorchamps") while <c>TrackEvent</c> is the race
    /// ("6 Hours of Spa-Francorchamps") — and the REST list yet another. Matching either field
    /// against any candidate, with containment as the fallback, is what bridges them.
    /// </summary>
    private static bool MatchesTrack(LmuResultDocument document, IReadOnlyCollection<string> trackNames)
    {
        if (trackNames.Count == 0) return true;

        return trackNames.Any(candidate =>
            NameMatches(document.TrackVenue, candidate) || NameMatches(document.TrackEvent, candidate));
    }

    /// <summary>The result file writes the VEH file name; the asset id is that name without its extension.</summary>
    private static bool MatchesCar(LmuDriver player, string carAssetId)
    {
        var stem = Path.GetFileNameWithoutExtension(player.VehFile);
        return string.Equals(stem, carAssetId, StringComparison.OrdinalIgnoreCase)
            || NameMatches(player.VehName, carAssetId);
    }

    private static bool NameMatches(string actual, string candidate)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(candidate)) return false;

        var left = Normalize(actual);
        var right = Normalize(candidate);
        return left == right || left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal);
    }

    /// <summary>
    /// Folds away the punctuation and spacing the same circuit is spelled with across the REST
    /// list and the result file ("Le Mans - 24 Heures" vs "Le Mans 24 Heures").
    /// </summary>
    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
