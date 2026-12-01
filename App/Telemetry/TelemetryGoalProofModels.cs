using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Telemetry;

/// <summary>
/// The exact frozen identity a formal attempt expects the recording to show. The reader verifies
/// the player name, car identity and track against every frame; <see cref="CarAssetId"/> and
/// <see cref="VehicleFile"/> must name the same native car, and <see cref="TrackNames"/> is the
/// frozen review/run name set used because shared memory exposes a track display name, not a hash.
/// </summary>
public sealed record TelemetryGoalIdentity(
    string PlayerName,
    string VehicleFile,
    string CarAssetId,
    string CarClass,
    string TrackAssetId,
    ImmutableArray<string> TrackNames);

/// <summary>One authored continuous-following threshold. Durations and gaps are native seconds.</summary>
public sealed record TelemetryFollowingGoal(string GoalId, double MaximumGapSeconds, double MinimumDurationSeconds);

/// <summary>
/// Everything the settlement owns when asking for telemetry proof. The reader validates the full
/// binding and expected identity itself; it can only echo (not independently derive) the execution
/// fingerprint, so callers must still compare the returned proof with this request and their
/// authoritative execution.
/// </summary>
public sealed record TelemetryGoalProofRequest(
    TelemetryBinding Binding,
    string ExecutionFingerprint,
    TelemetryGoalIdentity ExpectedIdentity,
    ImmutableArray<TelemetryFollowingGoal> FollowingGoals);

/// <summary>Lower-bound following proof for one authored goal. Decisive is true only on a proven
/// qualifying window; unresolved sampling never establishes failure.</summary>
public sealed record TelemetryGoalFollowing(
    string GoalId,
    double MaximumGapSeconds,
    double ProvenDurationSeconds,
    bool Decisive);

/// <summary>Observed lower bounds, not inferred pit services. Null start means unobserved/unknown compounds.</summary>
public sealed record TelemetryServiceProof(int RefuellingStops, int TyreChanges,
    int WetTyreChanges, int DryTyreChanges, bool? StartedOnWetTyres)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => RefuellingStops >= 0 && TyreChanges >= 0 && WetTyreChanges >= 0
        && DryTyreChanges >= 0 && (long)WetTyreChanges + DryTyreChanges <= TyreChanges;
}

/// <summary>
/// Durable telemetry evidence for star predicates. It is only produced from one unique, closed,
/// complete recording whose raw byte hashes/lengths and full binding are retained here. It proves
/// a lower bound of genuine on-track overtakes and continuous-passage-time following; it never
/// claims a failed predicate from missing/ambiguous telemetry.
/// </summary>
public sealed record TelemetryGoalProof(
    string Version,
    TelemetryBinding Binding,
    string ExecutionFingerprint,
    string RecordingId,
    string SummarySha256,
    long SummaryLength,
    string FramesSha256,
    long FramesLength,
    bool Complete,
    int ProvenOvertakes,
    bool OvertakesDecisive,
    ImmutableArray<TelemetryGoalFollowing> Following)
{
    public const string CurrentVersion = "telemetry-star-proof-v1";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TelemetryServiceProof? Services { get; init; }

    /// <summary>
    /// Settlement-side guard: a proof may only be used for the request it was produced for.
    /// It intentionally does not compare the minimum duration: a proven lower bound remains a
    /// lower bound if a later authoring pass uses a shorter minimum, and a longer minimum simply
    /// fails the threshold comparison. The maximum gap changes the measured quantity and must match.
    /// </summary>
    public bool Matches(TelemetryGoalProofRequest request)
    {
        if (request is null || Version != CurrentVersion || !Complete
            || Binding != request.Binding
            || !string.Equals(ExecutionFingerprint, request.ExecutionFingerprint, StringComparison.Ordinal)
            || Following.IsDefault)
            return false;
        if (Following.Length != request.FollowingGoals.Length) return false;
        foreach (var expected in request.FollowingGoals)
        {
            var matches = Following.Count(f => f is not null
                && string.Equals(f.GoalId, expected.GoalId, StringComparison.Ordinal)
                && f.MaximumGapSeconds == expected.MaximumGapSeconds);
            if (matches != 1) return false;
        }
        return true;
    }

    /// <summary>
    /// Structural checks available to persistence before it accepts a proof. Every nullable input is
    /// treated as hostile: corrupt JSON can set non-nullable strings/properties to null even when
    /// the C# type says otherwise, and that must be rejected rather than surface a NullReferenceException.
    /// </summary>
    public bool IsStructurallyValid()
    {
        if (Version != CurrentVersion || !Complete || Binding is null
            || Binding.Kind != SessionKind.Race || Binding.NativeSessionId <= 0
            || string.IsNullOrWhiteSpace(Binding.CareerId) || string.IsNullOrWhiteSpace(Binding.EventId)
            || string.IsNullOrWhiteSpace(Binding.AttemptId) || string.IsNullOrWhiteSpace(Binding.StageId)
            || string.IsNullOrWhiteSpace(Binding.SessionId) || string.IsNullOrWhiteSpace(Binding.RunId)
            || string.IsNullOrWhiteSpace(Binding.ContentSha256)
            || string.IsNullOrWhiteSpace(ExecutionFingerprint)
            || string.IsNullOrWhiteSpace(RecordingId)
            || !IsSha256(SummarySha256) || SummaryLength <= 0
            || !IsSha256(FramesSha256) || FramesLength <= 0
             || ProvenOvertakes < 0 || Following.IsDefault || Services is { IsValid: false })
            return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Following)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.GoalId) || !ids.Add(item.GoalId)
                || !double.IsFinite(item.MaximumGapSeconds) || item.MaximumGapSeconds <= 0
                || !double.IsFinite(item.ProvenDurationSeconds) || item.ProvenDurationSeconds < 0)
                return false;
        }
        return Following.SequenceEqual(Following.OrderBy(item => item.GoalId, StringComparer.Ordinal));
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>
/// Reads telemetry evidence for star predicates. Returns <see langword="null"/> for a missing,
/// ambiguous, incomplete, late-starting, wrong-binding, tampered or identity-mismatched recording;
/// such a result means Unknown, never zero.
/// </summary>
public interface ITelemetryGoalProofReader
{
    Task<TelemetryGoalProof?> ReadAsync(TelemetryGoalProofRequest request,
        CancellationToken cancellationToken = default);
}
