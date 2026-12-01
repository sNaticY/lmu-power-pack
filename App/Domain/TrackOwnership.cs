#nullable enable

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace LMUPowerPack.Domain;

/// <summary>
/// Tri-state ownership status for a single track.
///
/// <see cref="Unknown"/> is the unverified default: the app does not yet know whether the track
/// is owned or not, and must NOT treat that as "unowned" (which would wrongly lock content).
/// Only a verified snapshot distinguishes <see cref="Owned"/> from <see cref="Unowned"/>.
/// </summary>
public enum TrackOwnershipStatus
{
    Unknown = 0,
    Owned = 1,
    Unowned = 2
}

/// <summary>
/// Where a resolved track-ownership snapshot came from.
/// </summary>
public enum TrackOwnershipSource
{
    /// <summary>
    /// Offline default. Nothing has been verified against the player's real LMU content, so every
    /// track reports <see cref="TrackOwnershipStatus.Unknown"/>. No track list is guessed.
    /// </summary>
    UnverifiedOffline = 0,

    /// <summary>
    /// Reserved for a future, verified LMU REST integration. No such provider exists yet, and an
    /// implementation must not report this source unless ownership was actually verified.
    /// </summary>
    VerifiedLmu = 1
}

/// <summary>
/// An immutable snapshot of per-track ownership. Tracks use opaque string ids, exactly as the
/// existing <c>Ownership.Tracks</c> category; the snapshot never invents ids.
///
/// A track absent from <see cref="Tracks"/> is <see cref="TrackOwnershipStatus.Unknown"/>, so an
/// unverified snapshot (empty map) reports Unknown for every track and a verified snapshot only
/// asserts a status for the tracks it actually resolved.
///
/// This snapshot is informational only: it is NOT an admission/eligibility decision and is not
/// wired into <see cref="EligibilityEvaluator"/> or the UI. A future integration may feed it into
/// admission, but that is a separate decision.
/// </summary>
public sealed record TrackOwnershipSnapshot(
    IReadOnlyDictionary<string, TrackOwnershipStatus> Tracks,
    TrackOwnershipSource Source)
{
    /// <summary>True only when ownership was verified against LMU (not yet implemented).</summary>
    public bool IsVerified => Source == TrackOwnershipSource.VerifiedLmu;

    /// <summary>
    /// The tri-state status of a track. Unknown when the id is absent from the snapshot (or blank).
    /// </summary>
    public TrackOwnershipStatus StatusOf(string trackId) =>
        string.IsNullOrEmpty(trackId)
            ? TrackOwnershipStatus.Unknown
            : Tracks.TryGetValue(trackId, out var status)
                ? status
                : TrackOwnershipStatus.Unknown;

    /// <summary>
    /// The unverified default: empty map, so every track reports <see cref="TrackOwnershipStatus.Unknown"/>.
    /// </summary>
    public static TrackOwnershipSnapshot Unknown() => new(
        ImmutableDictionary<string, TrackOwnershipStatus>.Empty,
        TrackOwnershipSource.UnverifiedOffline);

    /// <summary>Builds a verified snapshot from explicit per-track statuses.</summary>
    public static TrackOwnershipSnapshot Verified(IReadOnlyDictionary<string, TrackOwnershipStatus> tracks) => new(
        tracks.ToImmutableDictionary(),
        TrackOwnershipSource.VerifiedLmu);
}

/// <summary>
/// Resolves per-track ownership. The contract is async so a future, verified LMU REST integration
/// can replace the default without changing call sites. Implementations must not report
/// <see cref="TrackOwnershipSource.VerifiedLmu"/> unless ownership was actually verified against
/// LMU.
/// </summary>
public interface ITrackOwnershipProvider
{
    Task<TrackOwnershipSnapshot> ResolveAsync(CancellationToken ct = default);
}

/// <summary>
/// Default offline provider: reports <see cref="TrackOwnershipStatus.Unknown"/> for every track
/// and never guesses an owned/unowned list. No LMU call, file probe, or config read is made.
/// This is used until a verified LMU integration exists.
/// </summary>
public sealed class UnverifiedOfflineTrackOwnershipProvider : ITrackOwnershipProvider
{
    public Task<TrackOwnershipSnapshot> ResolveAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(TrackOwnershipSnapshot.Unknown());
    }
}
