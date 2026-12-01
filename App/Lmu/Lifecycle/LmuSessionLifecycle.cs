using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu.Lifecycle;

public enum LmuSessionPhase
{
    Unknown,
    Qualifying,
    Race,
    Other
}

/// <summary>One read-only observation supplied by a trusted lifecycle source. It never implies finality.</summary>
public sealed record LmuSessionLifecycleObservation(
    LmuSessionPhase Phase,
    string? SessionToken,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string RawDigest,
    string? UnknownReason = null);

public enum QToRaceLifecycleState
{
    Observed,
    Unknown,
    Rejected
}

/// <summary>Trusted capture request bound before proof creation. It records the exact execution
/// context that authorized the observation; the proof cannot stamp a later run.</summary>
public sealed record QToRaceLifecycleContext(
    CareerId CareerId,
    AttemptId AttemptId,
    SessionId QualifyingSession,
    SessionId RaceSession,
    string ExecutionRunId,
    string ExecutionFingerprint,
    DateTimeOffset ExecutionStartedAtUtc);

/// <summary>
/// Typed Q→Race proof. It has a private constructor and no bool field; only the lifecycle evaluator
/// can create an Observed value from explicit ordered observations plus a verified execution context.
/// Q result collection alone is not this proof.
/// </summary>
public sealed class QToRaceLifecycleProof
{
    private QToRaceLifecycleProof(
        QToRaceLifecycleState state,
        SessionId qualifyingSession,
        SessionId raceSession,
        LmuSessionLifecycleObservation? qualifyingObservation,
        LmuSessionLifecycleObservation? raceObservation,
        QToRaceLifecycleContext? context,
        string reason)
    {
        State = state;
        QualifyingSession = qualifyingSession;
        RaceSession = raceSession;
        QualifyingObservation = qualifyingObservation;
        RaceObservation = raceObservation;
        Context = context;
        Reason = reason;
    }

    public QToRaceLifecycleState State { get; }
    public SessionId QualifyingSession { get; }
    public SessionId RaceSession { get; }
    public LmuSessionLifecycleObservation? QualifyingObservation { get; }
    public LmuSessionLifecycleObservation? RaceObservation { get; }
    public QToRaceLifecycleContext? Context { get; }
    public string Reason { get; }
    public DateTimeOffset? ObservedAtUtc => RaceObservation?.ObservedAtUtc;
    public string? Source => RaceObservation?.Source;
    public string? RawDigest => RaceObservation?.RawDigest;

    internal static QToRaceLifecycleProof Observed(
        SessionId qualifyingSession, SessionId raceSession,
        LmuSessionLifecycleObservation qualifying, LmuSessionLifecycleObservation race,
        QToRaceLifecycleContext context) =>
        new(QToRaceLifecycleState.Observed, qualifyingSession, raceSession, qualifying, race,
            context, "Trusted explicit Qualifying→Race lifecycle observations were observed in order.");

    internal static QToRaceLifecycleProof Unknown(
        SessionId qualifyingSession, SessionId raceSession, string reason,
        QToRaceLifecycleContext? context = null) =>
        new(QToRaceLifecycleState.Unknown, qualifyingSession, raceSession, null, null, context, reason);

    internal static QToRaceLifecycleProof Rejected(
        SessionId qualifyingSession, SessionId raceSession, string reason,
        QToRaceLifecycleContext? context = null) =>
        new(QToRaceLifecycleState.Rejected, qualifyingSession, raceSession, null, null, context, reason);
}

/// <summary>Read-only observer seam; it must not mutate LMU or fabricate a phase.</summary>
public interface ILmuSessionLifecycleObserver
{
    Task<LmuSessionLifecycleObservation> ObserveAsync(CancellationToken ct);
}

/// <summary>
/// Default production observer until a reliable explicit session discriminator is wired. It never
/// probes LMU and always returns Unknown with the reason, so Q→Race fails closed.
/// </summary>
public sealed class UnsupportedSessionLifecycleObserver : ILmuSessionLifecycleObserver
{
    public const string Reason =
        "No reliable explicit LMU session discriminator is wired. GetGameState has no verified session token; "
        + "the gameSession value exists only in a navigation-state test fixture. Q collected is not Q→Race proof.";

    public Task<LmuSessionLifecycleObservation> ObserveAsync(CancellationToken ct) =>
        Task.FromResult(new LmuSessionLifecycleObservation(
            LmuSessionPhase.Unknown, null, DateTimeOffset.UtcNow, "unsupported", string.Empty, Reason));
}

/// <summary>Explicit Q→Race proof source seam for a future lifecycle capture layer.</summary>
public interface IQToRaceTransitionSource
{
    Task<QToRaceLifecycleProof> CaptureAsync(
        SessionId qualifyingSession, SessionId raceSession, CancellationToken ct);
}

/// <summary>Default source before a trusted lifecycle capture exists; always Unknown, never fabricated.</summary>
public sealed class UnsupportedQToRaceTransitionSource : IQToRaceTransitionSource
{
    public Task<QToRaceLifecycleProof> CaptureAsync(
        SessionId qualifyingSession, SessionId raceSession, CancellationToken ct) =>
        Task.FromResult(QToRaceLifecycleProof.Unknown(
            qualifyingSession, raceSession, UnsupportedSessionLifecycleObserver.Reason));
}

/// <summary>
/// Pure positive evaluator. It requires explicit ordered Q and R phase observations with non-blank
/// tokens/digests; unknown/other phases, missing observations, same tokens, or wrong order fail closed.
/// </summary>
internal static class QToRaceLifecycleEvaluator
{
    internal static QToRaceLifecycleProof Evaluate(
        IReadOnlyList<LmuSessionLifecycleObservation> observations,
        SessionId qualifyingSession,
        SessionId raceSession) =>
        QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
            "A verified execution context captured before the observations is required.");

    internal static QToRaceLifecycleProof Evaluate(
        IReadOnlyList<LmuSessionLifecycleObservation> observations,
        QToRaceLifecycleContext context)
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(context);
        var qualifyingSession = context.QualifyingSession;
        var raceSession = context.RaceSession;
        if (string.IsNullOrWhiteSpace(qualifyingSession.Value)
            || string.IsNullOrWhiteSpace(raceSession.Value)
            || qualifyingSession == raceSession)
            return QToRaceLifecycleProof.Rejected(qualifyingSession, raceSession,
                "Distinct non-empty Qualifying and Race SessionIds are required.", context);
        if (context.CareerId.Value.Length == 0 || context.AttemptId.Value.Length == 0
            || string.IsNullOrWhiteSpace(context.ExecutionRunId)
            || string.IsNullOrWhiteSpace(context.ExecutionFingerprint)
            || context.ExecutionStartedAtUtc == default)
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "The capture request lacks Career/Attempt/Run/ExecutionFingerprint/start time.", context);

        if (observations.Any(observation => observation.Phase is not (LmuSessionPhase.Qualifying or LmuSessionPhase.Race)))
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "An unknown or non-scoring lifecycle phase was observed; Q→Race remains unknown.", context);

        var qualifying = observations.LastOrDefault(observation => observation.Phase == LmuSessionPhase.Qualifying);
        var race = observations.LastOrDefault(observation => observation.Phase == LmuSessionPhase.Race);
        if (qualifying is null || race is null)
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "Both explicit Qualifying and Race lifecycle observations are required.", context);
        if (qualifying.ObservedAtUtc < context.ExecutionStartedAtUtc
            || race.ObservedAtUtc < context.ExecutionStartedAtUtc)
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "A lifecycle observation predates the frozen execution dispatch.", context);
        if (qualifying.ObservedAtUtc >= race.ObservedAtUtc)
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "The Race observation is not strictly after the Qualifying observation.", context);
        if (!ValidObservation(qualifying) || !ValidObservation(race))
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "The lifecycle observation lacks a non-blank token, source, digest or timestamp.", context);
        if (string.Equals(qualifying.SessionToken, race.SessionToken, StringComparison.Ordinal))
            return QToRaceLifecycleProof.Unknown(qualifyingSession, raceSession,
                "Qualifying and Race observations carry the same session token; the transition is ambiguous.", context);

        return QToRaceLifecycleProof.Observed(qualifyingSession, raceSession, qualifying, race, context);
    }

    private static bool ValidObservation(LmuSessionLifecycleObservation observation) =>
        !string.IsNullOrWhiteSpace(observation.SessionToken)
        && !string.IsNullOrWhiteSpace(observation.Source)
        && !string.IsNullOrWhiteSpace(observation.RawDigest)
        && observation.ObservedAtUtc != default;
}

/// <summary>Digest helper for a future observer; keeps raw observation identity stable.</summary>
internal static class LmuLifecycleDigest
{
    internal static string Of(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
}
