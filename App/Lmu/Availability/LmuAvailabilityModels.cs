using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace LMUPowerPack.Lmu.Availability;

/// <summary>Which enrollment checkpoint requested the live LMU ownership read.</summary>
public enum LmuAvailabilityPurpose
{
    Enrollment,
    PreDispatchRecheck
}

public enum LmuAvailabilityStatus
{
    NotVerified,
    Verified
}

/// <summary>The only three identities this contract verifies. DLC/licence ownership is out of scope.</summary>
public enum LmuAvailabilityComponent
{
    Season,
    Track,
    Car
}

public enum LmuAvailabilityState
{
    /// <summary>Exact identity matched and LMU explicitly reported the asset usable.</summary>
    Verified,
    /// <summary>Exact identity matched but LMU explicitly reported it not owned.</summary>
    NotOwned,
    /// <summary>The requested exact identity was absent from the response.</summary>
    Missing,
    /// <summary>More than one response entry matched the requested exact identity.</summary>
    Ambiguous,
    /// <summary>The response or the target entry was structurally malformed.</summary>
    Malformed,
    /// <summary>The season read-back did not equal the requested season.</summary>
    Mismatch,
    /// <summary>The read-only HTTP call failed, returned a non-2xx status, or timed out.</summary>
    RequestFailed,
    /// <summary>Cancellation stopped verification.</summary>
    Cancelled,
    /// <summary>Verification stopped before this component could be read.</summary>
    NotEvaluated
}

/// <summary>
/// Exact native identities to verify. There is deliberately no owned flag, no display-name lookup,
/// no season switch and no caller-authored proof field.
/// </summary>
public sealed record LmuAvailabilityRequest(
    Guid RequestId,
    string SeasonId,
    string TrackAssetId,
    string CarAssetId,
    string? ExpectedCarClass = null);

public sealed record LmuAvailabilityIssue(string Code, string Detail);

/// <summary>Ordered raw read-back evidence; the season is checked either side of each asset read.</summary>
public sealed record LmuAvailabilityReadEvidence(
    int Sequence,
    string Role,
    string Path,
    int StatusCode,
    bool Reached,
    string? RawResponseDigest);

public static class LmuAvailabilityReadRoles
{
    public const string SeasonBeforeTracks = "season-1";
    public const string Tracks = "tracks";
    public const string SeasonBeforeVehicles = "season-2";
    public const string Vehicles = "vehicles";
    public const string SeasonAfterVehicles = "season-3";

    public static readonly ImmutableArray<string> RequiredBracket =
        [SeasonBeforeTracks, Tracks, SeasonBeforeVehicles, Vehicles, SeasonAfterVehicles];
}

/// <summary>One per-category observation. A failed category never overwrites the others.</summary>
public sealed record LmuAvailabilityComponentProof(
    LmuAvailabilityComponent Component,
    string RequestedId,
    string? MatchedId,
    bool? ReportedOwned,
    LmuAvailabilityState State,
    string? RawResponseDigest,
    ImmutableArray<LmuAvailabilityIssue> Issues);

/// <summary>
/// Provider-created, read-only proof of what LIVE LMU reported at one instant. This is not a Steam
/// entitlement, not a manual ownership declaration and not persisted career ownership. The public
/// surface has no owned-bool setter and no public constructor; only <see cref="LmuAvailabilityService"/>
/// can create a verified snapshot.
/// </summary>
public sealed class LmuAvailabilitySnapshot
{
    public const string ProtocolVersion = "lmu-availability-v1";
    public const string SourceId = "lmu_live_readonly";
    public const string ReportLabel = "lmu_reported_usable";
    public const string ReportDescription = "LMU reports available";

    private LmuAvailabilitySnapshot(
        LmuAvailabilityRequest request,
        LmuAvailabilityPurpose purpose,
        DateTimeOffset capturedAtUtc,
        string rawResponseDigest,
        LmuAvailabilityStatus status,
        ImmutableArray<LmuAvailabilityComponentProof> components,
        ImmutableArray<LmuAvailabilityReadEvidence> reads,
        ImmutableArray<LmuAvailabilityIssue> issues)
    {
        Request = request;
        Purpose = purpose;
        CapturedAtUtc = capturedAtUtc;
        RawResponseDigest = rawResponseDigest;
        Status = status;
        Components = components;
        Reads = reads;
        Issues = issues;
    }

    public LmuAvailabilityRequest Request { get; }
    public LmuAvailabilityPurpose Purpose { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public string ProviderVersion => ProtocolVersion;
    public string Source => SourceId;
    public string Label => ReportLabel;
    public string Description => ReportDescription;
    public string RawResponseDigest { get; }
    public LmuAvailabilityStatus Status { get; }
    public ImmutableArray<LmuAvailabilityComponentProof> Components { get; }
    public ImmutableArray<LmuAvailabilityReadEvidence> Reads { get; }
    public ImmutableArray<LmuAvailabilityIssue> Issues { get; }
    public LmuAsset? Vehicle { get; private set; }

    internal LmuAvailabilitySnapshot WithVehicle(LmuAsset? vehicle)
    {
        Vehicle = vehicle;
        return this;
    }

    /// <summary>
    /// Only all three exact categories verified, with no issue and the complete
    /// season→tracks→season→vehicles→season read bracket, is usable. Explicit false, missing,
    /// ambiguity, malformed data, HTTP failure, drift and cancellation all leave this false.
    /// </summary>
    public bool IsVerified =>
        Status == LmuAvailabilityStatus.Verified
        && Components.Length == 3
        && Components.Select(component => component.Component)
            .SequenceEqual([LmuAvailabilityComponent.Season, LmuAvailabilityComponent.Track, LmuAvailabilityComponent.Car])
        && Components.All(component => component.State == LmuAvailabilityState.Verified)
        && Reads.Length == LmuAvailabilityReadRoles.RequiredBracket.Length
        && Reads.Select(read => read.Role).SequenceEqual(LmuAvailabilityReadRoles.RequiredBracket)
        && Reads.All(read => read.Reached && read.StatusCode is >= 200 and < 300 && read.RawResponseDigest is not null)
        && !Issues.IsDefault
        && Issues.IsEmpty;

    public bool IsFreshAt(DateTimeOffset now, TimeSpan maxAge) =>
        maxAge >= TimeSpan.Zero
        && now >= CapturedAtUtc
        && now - CapturedAtUtc <= maxAge;

    /// <summary>Enrollment/pre-dispatch use must check both this proof and its age.</summary>
    public bool IsUsableAt(DateTimeOffset now, TimeSpan maxAge) => IsVerified && IsFreshAt(now, maxAge);

    internal static LmuAvailabilitySnapshot Create(
        LmuAvailabilityRequest request,
        LmuAvailabilityPurpose purpose,
        DateTimeOffset capturedAtUtc,
        ImmutableArray<LmuAvailabilityComponentProof> components,
        ImmutableArray<LmuAvailabilityReadEvidence> reads,
        ImmutableArray<LmuAvailabilityIssue> issues)
    {
        var componentCopy = components.IsDefault ? ImmutableArray<LmuAvailabilityComponentProof>.Empty : components;
        var readCopy = reads.IsDefault ? ImmutableArray<LmuAvailabilityReadEvidence>.Empty : reads;
        var issueCopy = issues.IsDefault ? ImmutableArray<LmuAvailabilityIssue>.Empty : issues;
        var verified = !issues.IsDefault
            && componentCopy.Length == 3
            && componentCopy.Select(component => component.Component)
                .SequenceEqual([LmuAvailabilityComponent.Season, LmuAvailabilityComponent.Track, LmuAvailabilityComponent.Car])
            && componentCopy.All(component => component.State == LmuAvailabilityState.Verified)
            && readCopy.Length == LmuAvailabilityReadRoles.RequiredBracket.Length
            && readCopy.Select(read => read.Role).SequenceEqual(LmuAvailabilityReadRoles.RequiredBracket)
            && readCopy.All(read => read.Reached && read.StatusCode is >= 200 and < 300 && read.RawResponseDigest is not null)
            && issueCopy.IsEmpty;
        var digestInput = string.Join('\n', readCopy.Select(read => read.RawResponseDigest ?? "-"));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput)));
        return new LmuAvailabilitySnapshot(request, purpose, capturedAtUtc, digest,
            verified ? LmuAvailabilityStatus.Verified : LmuAvailabilityStatus.NotVerified,
            componentCopy, readCopy, issueCopy);
    }
}

/// <summary>Future enrollment and pre-dispatch coordinator seam.</summary>
public interface ILmuAvailabilityVerifier
{
    Task<LmuAvailabilitySnapshot> VerifyEnrollmentAsync(
        LmuAvailabilityRequest request, CancellationToken ct = default);

    Task<LmuAvailabilitySnapshot> VerifyPreDispatchAsync(
        LmuAvailabilityRequest request, CancellationToken ct = default);
}
