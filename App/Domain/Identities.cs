using System;

namespace LMUPowerPack.Domain;

/// <summary>
/// Identifies a local career slot. Stable across the lifetime of the slot.
/// </summary>
public readonly record struct CareerId(string Value);

/// <summary>
/// Identifies a content event definition. Stable; does not include edition/attempt/version.
/// </summary>
public readonly record struct EventId(string Value);

/// <summary>
/// Identifies one attempt (a championship edition, or one single-event attempt).
/// Generated fresh on each entry; never reused across retries/editions.
/// </summary>
public readonly record struct AttemptId(string Value)
{
    public static AttemptId New() => new(Guid.NewGuid().ToString("N"));
}

/// <summary>
/// Identifies a stage (one round) inside a championship, or the single round of a single event.
/// </summary>
public readonly record struct StageId(string Value);

/// <summary>
/// Stable goal identifier. Must be semantically stable across content updates;
/// a changed goal must get a new id so previously-claimed stars are not misread.
/// </summary>
public readonly record struct StableGoalId(string Value);

/// <summary>
/// Identifies one session (qualifying / race / practice / rating). Stable across technical
/// restarts: a restart produces a new RunId while the SessionId is unchanged. Exactly one safety
/// settlement is allowed per SessionId (see SafetyEngine's ledger idempotency).
/// </summary>
public readonly record struct SessionId(string Value);

/// <summary>
/// Composite unique key for a claimed goal: (CareerId, StableGoalId).
/// Claim dedupe is keyed on this pair: a goal is claimed at most once per career,
/// across retries and championship editions. Different careers are independent.
/// </summary>
public readonly record struct ClaimedGoalKey(CareerId CareerId, StableGoalId GoalId);
