#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Domain;

// ---------------------------------------------------------------------------
// Safety score / license-grade engine (pure rules, no IO).
//
// This engine computes the safety-score / license-grade change for one settled
// session from TYPED, UPSTREAM-VERIFIED facts. It does NOT extract x from LMU,
// does NOT infer corners, does NOT read result XML, and does NOT persist
// anything. The completed-corner count, the x count, and the final-DNF flag all
// arrive here as already-verified input facts (see SessionSafetyFacts), and the
// per-record ordering is required (never an aggregate) so each record can be
// placed at the correct 400-record tier.
//
// The current formula uses effective X, completed corners and the stored
// history window. Historical settlements retain their original diagnostics.
//
// DNF extra-4x placement (user-confirmed): the 4 extra x records are placed at
// the NEWEST end of the session's own timeline, immediately after all actual
// session records. In the newest-first history window they therefore land at
// indices 0..3 (the newest tier).
//
// Fail-closed: any invalid fact (unknown record/session/source enum values, an
// empty SessionId, a prior history window that is oversized or contains an
// invalid kind/session/source) is refused before any settle or replay, as is any
// malformed ledger entry. Synthetic fixture and verified LMU provenance are never
// mixed in one career (§5): a same-session replay with a differing fingerprint is
// refused as a conflict first; otherwise a source mismatch against the career's
// history or ledger is refused. The engine never throws for bad input; it returns
// Invalid/MixedSource/ConflictReplay. All caller-owned lists are snapshotted into
// immutable storage up front so neither the caller nor the returned result can
// mutate shared state underneath.
// ---------------------------------------------------------------------------

/// <summary>Kind of safety session. Determines x weight (qualifying x0.3) and whether it scores.</summary>
public enum SessionKind
{
    Practice = 0,
    Qualifying = 1,
    Race = 2
}

/// <summary>
/// Provenance of the facts feeding one settlement. A synthetic test fixture and a real verified
/// LMU fact set must never be mixed within one settlement; because this is a single value per
/// session, mixing is structurally impossible.
/// </summary>
public enum FactSource
{
    SyntheticFixture = 0,
    VerifiedLmu = 1
}

/// <summary>One ordered record kind: a completed corner or a single x.</summary>
public enum SafetyRecordKind
{
    Corner = 0,
    X = 1
}

/// <summary>One chronologically-ordered, upstream-verified fact (a completed corner or a single x).</summary>
public readonly record struct SafetyRecord(SafetyRecordKind Kind);

/// <summary>
/// Typed, upstream-verified session facts for one safety settlement. Pure input; no IO. The engine
/// trusts the verifier: it never extracts x, never infers corners, and never reads LMU evidence.
/// </summary>
public sealed record SessionSafetyFacts
{
    public required SessionId SessionId { get; init; }
    public required SessionKind Kind { get; init; }

    /// <summary>Frozen private-qualifying mode; its final positive or negative change is scaled by 0.2.</summary>
    public bool IsPrivateQualifying { get; init; }

    /// <summary>
    /// Chronologically ordered (oldest first) records for this session. Within a lap, corners come
    /// before that lap's x, and the lap's x follow in event order. The per-record ordering is
    /// required so each record lands on the correct 400-record tier; an aggregate (totals only) has
    /// no such ordering and must not be supplied here.
    /// </summary>
    public required IReadOnlyList<SafetyRecord> Records { get; init; }

    /// <summary>Whether the session ended in a verifiable final DNF (adds 4 x exactly once).</summary>
    public required bool HasFinalDnf { get; init; }

    /// <summary>Where the facts came from. Fixture and verified facts are never mixed.</summary>
    public required FactSource Source { get; init; }
}

/// <summary>
/// One entry in the immutable 2000-record history window, stored newest-first (index 0 = newest).
/// Each entry remembers its session kind so a qualifying x can be weighted x0.3 when the raw
/// history score is recomputed; practice entries never appear (practice is never recorded).
/// </summary>
public sealed record SafetyHistoryEntry(
    SafetyRecordKind Kind,
    SessionKind SessionKind,
    FactSource Source);

/// <summary>
/// Current per-career safety state: the history window (newest-first, at most 2000 records), the
/// license grade and the in-grade score. Pure; the engine snapshots <see cref="History"/> into
/// immutable storage and returns a new instance rather than mutating or aliasing the caller's list.
/// </summary>
public sealed record SafetyState
{
    public required LicenseGrade Grade { get; init; }
    public required decimal GradeScore { get; init; }
    public required IReadOnlyList<SafetyHistoryEntry> History { get; init; }

    /// <summary>A brand-new career: R 2.5, empty history.</summary>
    public static SafetyState New() => new()
    {
        Grade = LicenseGrade.R,
        GradeScore = 2.5m,
        History = Array.Empty<SafetyHistoryEntry>()
    };
}

/// <summary>
/// Deterministic fingerprint of a settled session. Two settlements of the same SessionId are
/// idempotent iff their fingerprints are equal; a differing fingerprint is a conflict replay and is
/// refused (fail-closed). Includes session kind, source, the ordered record sequence and the DNF
/// flag, so a replay that describes different facts — or mixes fixture/verified provenance — cannot
/// silently pass as the same settlement.
/// </summary>
public sealed record SessionFingerprint
{
    public required SessionKind Kind { get; init; }
    public required FactSource Source { get; init; }
    public required string RecordSequence { get; init; }
    public required bool HasFinalDnf { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPrivateQualifying { get; init; }
}

/// <summary>
/// A settled session's ledger entry: the fingerprint plus the numeric diagnostics of the first
/// settlement (so an idempotent replay can return the original result without re-entering).
/// </summary>
public sealed record SettledSession(SessionFingerprint Fingerprint, SafetyDiagnostics Diagnostics);

/// <summary>
/// Structured numeric diagnostics for a settled session. The UI derives human-readable text from
/// these; tests assert the numbers directly. No natural-language copy lives here.
/// </summary>
public sealed record SafetyDiagnostics
{
    /// <summary>Null for legacy settlements. Stored diagnostics remain authoritative on replay.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RulesVersion { get; init; }

    /// <summary>Actual x count, before the DNF extra 4.</summary>
    public required int ActualX { get; init; }

    /// <summary>4 when the session had a verifiable final DNF, otherwise 0.</summary>
    public required int DnfExtraX { get; init; }

    /// <summary>ActualX + DnfExtraX before distance or session weighting.</summary>
    public required int TotalX { get; init; }

    /// <summary>X after the settlement version's distance or session weighting, used for the base change.</summary>
    public required decimal EffectiveX { get; init; }

    /// <summary>Single-session base change from the piecewise function of EffectiveX.</summary>
    public required decimal BaseChange { get; init; }

    /// <summary>Raw history score over the post-add window (0..20 when non-empty).</summary>
    public required decimal RawHistoryScore { get; init; }

    /// <summary>History normalized = clamp(raw,0,20)/20; 0.5 when the window is empty.</summary>
    public required decimal HistoryNormalized { get; init; }

    /// <summary>Current (pre-change) license normalized = clamp((score-offset)/5,0,1).</summary>
    public required decimal LicenseNormalized { get; init; }

    /// <summary>Base + history correction and participation scaling, then private qualifying x0.2.</summary>
    public required decimal FinalChange { get; init; }

    /// <summary>Net grade steps applied: positive = promotions, negative = demotions.</summary>
    public required int GradeSteps { get; init; }

    /// <summary>Completed corners added to the history window.</summary>
    public required int AddedCornerCount { get; init; }

    /// <summary>x records added to the history window (actual x + DNF extra x).</summary>
    public required int AddedXCount { get; init; }

    /// <summary>Records truncated off the oldest end when the window exceeded 2000.</summary>
    public required int DroppedRecordCount { get; init; }
}

/// <summary>Outcome of a safety settlement attempt. Exactly one case is produced per call.</summary>
public abstract record SafetySettlementResult
{
    private SafetySettlementResult() { }

    /// <summary>Settled for the first time: new state + ledger + diagnostics.</summary>
    public sealed record Settled(
        SafetyState State,
        ImmutableDictionary<SessionId, SettledSession> Ledger,
        SafetyDiagnostics Diagnostics) : SafetySettlementResult;

    /// <summary>
    /// Idempotent replay: same SessionId and equal fingerprint already settled, so nothing is
    /// re-entered. <see cref="State"/> is the caller's CURRENT state unchanged (the latest state,
    /// never rolled back to an earlier snapshot); <see cref="Diagnostics"/> is the ORIGINAL
    /// first-settlement diagnostics held in the ledger.
    /// </summary>
    public sealed record AlreadySettled(
        SafetyState State,
        ImmutableDictionary<SessionId, SettledSession> Ledger,
        SafetyDiagnostics Diagnostics) : SafetySettlementResult;

    /// <summary>Same SessionId but a conflicting fingerprint; refused (no overwrite, no re-entry).</summary>
    public sealed record ConflictReplay(SessionId SessionId) : SafetySettlementResult;

    /// <summary>Practice session: zero change, never enters history or the ledger, no DNF penalty.</summary>
    public sealed record PracticeIgnored(
        SafetyState State,
        ImmutableDictionary<SessionId, SettledSession> Ledger) : SafetySettlementResult;

    /// <summary>
    /// Refused: the incoming facts' provenance differs from the career's established provenance.
    /// Synthetic fixture and verified LMU facts must never be mixed within one career (§5).
    /// Nothing is changed.
    /// </summary>
    public sealed record MixedSource(
        FactSource ExistingSource,
        FactSource IncomingSource) : SafetySettlementResult;

    /// <summary>Invalid input; refused before any state change.</summary>
    public sealed record Invalid(string Reason) : SafetySettlementResult;
}

/// <summary>
/// Pure safety-scoring engine. Uses decimal arithmetic for the formula and grade thresholds.
/// </summary>
public static class SafetyEngine
{
    /// <summary>Maximum size of the retained history window (most recent N records).</summary>
    public const int MaxHistoryRecords = 2000;
    public const int FullGainCornerCount = 50;
    public const int PrivateQualifyingRulesVersion = 3;
    public const int ContinuousContactRulesVersion = 4;
    public const int CurrentRulesVersion = ContinuousContactRulesVersion;
    public const decimal PrivateQualifyingMultiplier = 0.2m;
    private const int RaceReferenceCornerCount = 100;
    private const decimal HistoryCorrectionWeight = 0.10m;

    /// <summary>
    /// Settles one session's safety facts against the current per-career state and ledger.
    ///
    /// Idempotency (fail-closed, pure):
    /// - Practice: zero change, never entered into history or the ledger (a practice session is not
    ///   a safety settlement).
    /// - A SessionId already present in the ledger with an EQUAL fingerprint is an idempotent replay
    ///   (AlreadySettled): nothing is re-entered. It returns the caller's CURRENT state unchanged —
    ///   never rolled back to an earlier snapshot — and the ORIGINAL first-settlement diagnostics
    ///   held in the ledger. The engine trusts the caller to supply the current state; it does not
    ///   persist state itself and therefore cannot detect (and does not reject) a stale caller state.
    /// - A SessionId present with a DIFFERENT fingerprint is a conflict and is refused
    ///   (ConflictReplay): the settled result is never overwritten.
    /// - A SessionId not present is settled and recorded.
    ///
    /// All caller-owned collections are snapshotted into immutable storage before any computation,
    /// and every returned <see cref="SafetyState"/> carries an immutable history snapshot, so the
    /// result can never be mutated underneath the caller. Invalid facts, malformed prior state, and
    /// malformed ledger entries (empty SessionId key, null fingerprint/diagnostics, invalid
    /// fingerprint fields) are refused (Invalid) before any settle or replay; this method never
    /// throws for bad input.
    ///
    /// Provenance (fail-closed): a career's safety history and ledger must be a single, consistent
    /// <see cref="FactSource"/> — synthetic fixture and verified LMU facts are never mixed (§5).
    /// Practice is exempt (it records nothing). Result precedence: a same-SessionId replay whose
    /// fingerprint differs (which includes a differing source) is refused as
    /// <see cref="SafetySettlementResult.ConflictReplay"/> first (§7). Otherwise — a new session, or a
    /// same-fingerprint replay — any history entry or settled ledger session whose source differs from
    /// the incoming facts is refused as <see cref="SafetySettlementResult.MixedSource"/>. The ledger is
    /// checked because it is the durable record that survives history eviction. A brand-new career
    /// (empty history + empty ledger) accepts any source, and that first source becomes its established
    /// provenance.
    ///
    /// The ledger is per-career. A SessionId appearing in two DIFFERENT careers' ledgers is a
    /// cross-career collision outside this pure per-career engine; surfacing it is the orchestration
    /// (Flow) layer's responsibility and requires a user decision — this engine does not invent one.
    /// </summary>
    public static SafetySettlementResult Settle(
        SafetyState state,
        SessionSafetyFacts facts,
        ImmutableDictionary<SessionId, SettledSession> ledger)
    {
        if (state is null)
            return Fail("state is required.");
        if (facts is null)
            return Fail("facts is required.");
        if (ledger is null)
            return Fail("ledger is required.");

        // --- Fail-closed validation of facts. ---
        if (string.IsNullOrWhiteSpace(facts.SessionId.Value))
            return Fail("facts.SessionId must not be empty.");
        if (facts.Kind is not (SessionKind.Practice or SessionKind.Qualifying or SessionKind.Race))
            return Fail($"Unknown session kind '{facts.Kind}'.");
        if (facts.IsPrivateQualifying && facts.Kind != SessionKind.Qualifying)
            return Fail("Private qualifying mode requires a qualifying session.");
        if (facts.Source is not (FactSource.SyntheticFixture or FactSource.VerifiedLmu))
            return Fail($"Unknown fact source '{facts.Source}'.");
        if (facts.Records is null)
            return Fail("facts.Records is required.");
        foreach (var r in facts.Records)
        {
            if (r.Kind is not (SafetyRecordKind.Corner or SafetyRecordKind.X))
                return Fail($"Unknown record kind '{r.Kind}'.");
        }

        // --- Fail-closed validation of the prior state. ---
        if (state.Grade is not (LicenseGrade.R or LicenseGrade.D or LicenseGrade.C or LicenseGrade.B or LicenseGrade.A))
            return Fail($"Unknown license grade '{state.Grade}'.");
        if (state.GradeScore < 0m || state.GradeScore > 5m)
            return Fail($"License score '{state.GradeScore}' is outside the documented 0..5 range.");
        if (state.History is null)
            return Fail("state.History is required.");
        if (state.History.Count > MaxHistoryRecords)
            return Fail($"History window has {state.History.Count} records; the maximum is {MaxHistoryRecords}.");
        foreach (var e in state.History)
        {
            if (e.Kind is not (SafetyRecordKind.Corner or SafetyRecordKind.X))
                return Fail($"History contains an unknown record kind '{e.Kind}'.");
            if (e.SessionKind is not (SessionKind.Qualifying or SessionKind.Race))
                return Fail($"History contains an invalid session kind '{e.SessionKind}' (practice/unknown is never recorded).");
            if (e.Source is not (FactSource.SyntheticFixture or FactSource.VerifiedLmu))
                return Fail($"History contains an unknown fact source '{e.Source}'.");
        }

        // --- Immutable snapshots (never alias or mutate caller-owned lists). ---
        var history = ImmutableArray.CreateRange(state.History);
        var records = ImmutableArray.CreateRange(facts.Records);

        if (facts.Kind == SessionKind.Practice)
            return new SafetySettlementResult.PracticeIgnored(Rebuild(state, history), ledger);

        // Validate the ledger first (fail-closed): any malformed entry (empty SessionId key, null
        // fingerprint/diagnostics, invalid fingerprint fields) is refused before any settle or replay.
        var ledgerError = ValidateLedger(ledger);
        if (ledgerError is not null)
            return Fail(ledgerError);

        var fingerprint = ComputeFingerprint(facts, records);

        // Result precedence for a SessionId already in the ledger:
        //   1. different fingerprint -> ConflictReplay (even if the source also differs), per §7;
        //   2. same fingerprint      -> fall through to the single-source check, then AlreadySettled.
        SettledSession? replay = null;
        if (ledger.TryGetValue(facts.SessionId, out var existing))
        {
            // Old settlements did not retain the qualifying mode. Replays keep their original
            // diagnostics and score even when the frozen execution now supplies that mode.
            var replayFingerprint = existing.Diagnostics.RulesVersion is >= PrivateQualifyingRulesVersion
                ? fingerprint : fingerprint with { IsPrivateQualifying = false };
            if (existing.Fingerprint != replayFingerprint)
                return new SafetySettlementResult.ConflictReplay(facts.SessionId);
            replay = existing;
        }

        // Single-source invariant (§5): synthetic fixture and verified LMU facts are never mixed in
        // one career. Applied to both new sessions and same-fingerprint replays. The ledger — not just
        // the 2000-record history — is checked because it is the durable record that survives history
        // eviction. A brand-new career (empty history + empty ledger) accepts any source, and that
        // first source becomes its established provenance.
        FactSource? mixedSource = null;
        foreach (var e in history)
        {
            if (e.Source != facts.Source) { mixedSource = e.Source; break; }
        }
        if (mixedSource is null)
        {
            foreach (var kv in ledger)
            {
                if (kv.Value.Fingerprint.Source != facts.Source) { mixedSource = kv.Value.Fingerprint.Source; break; }
            }
        }
        if (mixedSource is { } existingSource)
            return new SafetySettlementResult.MixedSource(existingSource, facts.Source);

        if (replay is not null)
            return new SafetySettlementResult.AlreadySettled(Rebuild(state, history), ledger, replay.Diagnostics);

        var newWindow = BuildWindow(history, facts, records);
        var diagnostics = ComputeDiagnostics(state, facts, records, newWindow);
        var (grade, score, steps) = ApplyGradeChange(state.Grade, state.GradeScore, diagnostics.FinalChange);
        diagnostics = diagnostics with { GradeSteps = steps };

        var newState = new SafetyState
        {
            Grade = grade,
            GradeScore = score,
            History = newWindow
        };

        var newLedger = ledger.SetItem(facts.SessionId, new SettledSession(fingerprint, diagnostics));

        return new SafetySettlementResult.Settled(newState, newLedger, diagnostics);
    }

    private static SafetySettlementResult Fail(string reason) => new SafetySettlementResult.Invalid(reason);

    /// <summary>
    /// Fail-closed validation of the caller-provided ledger: every entry must have a non-empty
    /// SessionId key, a non-null settled session, a non-null fingerprint with a defined session kind,
    /// a defined source, a non-null 'C'/'X'-only record sequence, and non-null diagnostics. Returns a
    /// reason on the first malformed entry, or null when the whole ledger is well-formed.
    /// </summary>
    private static string? ValidateLedger(ImmutableDictionary<SessionId, SettledSession> ledger)
    {
        foreach (var kv in ledger)
        {
            if (string.IsNullOrWhiteSpace(kv.Key.Value))
                return "ledger contains an empty SessionId.";
            var settled = kv.Value;
            if (settled is null)
                return "ledger contains a null settled session.";
            var f = settled.Fingerprint;
            if (f is null)
                return "ledger contains a null fingerprint.";
            if (settled.Diagnostics is null)
                return "ledger contains null diagnostics.";
            if (f.Kind is not (SessionKind.Qualifying or SessionKind.Race))
                return $"ledger contains an invalid fingerprint session kind '{f.Kind}'.";
            if (f.IsPrivateQualifying && (f.Kind != SessionKind.Qualifying
                || settled.Diagnostics.RulesVersion is not >= PrivateQualifyingRulesVersion))
                return "ledger contains an invalid private qualifying mode.";
            if (f.Source is not (FactSource.SyntheticFixture or FactSource.VerifiedLmu))
                return $"ledger contains an invalid fingerprint source '{f.Source}'.";
            if (f.RecordSequence is null)
                return "ledger contains a null fingerprint record sequence.";
            foreach (var c in f.RecordSequence)
            {
                if (c is not ('C' or 'X'))
                    return "ledger contains an invalid fingerprint record sequence.";
            }
        }
        return null;
    }

    /// <summary>Rebuilds a state sharing the same grade/score but with an immutable history snapshot.</summary>
    private static SafetyState Rebuild(SafetyState state, ImmutableArray<SafetyHistoryEntry> history) =>
        new() { Grade = state.Grade, GradeScore = state.GradeScore, History = history };

    /// <summary>
    /// Builds the new history window by prepending this session's records (newest-first) to the old
    /// window and truncating to the most recent <see cref="MaxHistoryRecords"/>.
    /// The DNF extra 4x are the newest entries (indices 0..3), immediately after the actual records
    /// in the session's own timeline, so they are prepended first.
    /// </summary>
    private static ImmutableArray<SafetyHistoryEntry> BuildWindow(
        ImmutableArray<SafetyHistoryEntry> oldWindow,
        SessionSafetyFacts facts,
        ImmutableArray<SafetyRecord> records)
    {
        var merged = new List<SafetyHistoryEntry>(records.Length + (facts.HasFinalDnf ? 4 : 0) + oldWindow.Length);

        if (facts.HasFinalDnf)
        {
            for (int i = 0; i < 4; i++)
                merged.Add(new SafetyHistoryEntry(SafetyRecordKind.X, facts.Kind, facts.Source));
        }

        // Actual records are oldest-first; reversed they are newest-first.
        for (int i = records.Length - 1; i >= 0; i--)
            merged.Add(new SafetyHistoryEntry(records[i].Kind, facts.Kind, facts.Source));

        merged.AddRange(oldWindow);

        if (merged.Count > MaxHistoryRecords)
            merged.RemoveRange(MaxHistoryRecords, merged.Count - MaxHistoryRecords);

        return ImmutableArray.CreateRange(merged);
    }

    private static SafetyDiagnostics ComputeDiagnostics(
        SafetyState state,
        SessionSafetyFacts facts,
        ImmutableArray<SafetyRecord> records,
        ImmutableArray<SafetyHistoryEntry> newWindow)
    {
        int actualX = 0;
        int corners = 0;
        foreach (var r in records)
        {
            if (r.Kind == SafetyRecordKind.Corner) corners++;
            else actualX++;
        }

        int dnfExtra = facts.HasFinalDnf ? 4 : 0;
        int totalX = actualX + dnfExtra;

        decimal effectiveX = facts.Kind == SessionKind.Race
            ? actualX * (decimal)RaceReferenceCornerCount / Math.Max(corners, RaceReferenceCornerCount) + dnfExtra
            : totalX * XWeightMultiplier(facts.Kind);
        decimal baseChange = BaseChange(effectiveX);

        decimal raw = RawHistoryScore(newWindow);
        decimal historyNorm = HistoryNormalized(newWindow, raw);
        decimal licenseNorm = LicenseNormalized(state.Grade, state.GradeScore);

        decimal finalChange = baseChange + HistoryCorrectionWeight * (historyNorm - licenseNorm);
        if (finalChange > 0m)
            finalChange *= Math.Min(corners / (decimal)FullGainCornerCount, 1m);
        if (facts.IsPrivateQualifying)
            finalChange *= PrivateQualifyingMultiplier;

        int dropped = Math.Max(0, state.History.Count + corners + actualX + dnfExtra - MaxHistoryRecords);

        return new SafetyDiagnostics
        {
            RulesVersion = CurrentRulesVersion,
            ActualX = actualX,
            DnfExtraX = dnfExtra,
            TotalX = totalX,
            EffectiveX = effectiveX,
            BaseChange = baseChange,
            RawHistoryScore = raw,
            HistoryNormalized = historyNorm,
            LicenseNormalized = licenseNorm,
            FinalChange = finalChange,
            GradeSteps = 0, // filled by the caller after the grade change is applied
            AddedCornerCount = corners,
            AddedXCount = actualX + dnfExtra,
            DroppedRecordCount = dropped
        };
    }

    private static decimal RawHistoryScore(ImmutableArray<SafetyHistoryEntry> window)
    {
        decimal sum = 0m;
        for (int i = 0; i < window.Length; i++)
        {
            var (cornerWeight, xWeight) = TierWeights(i);
            var entry = window[i];
            if (entry.Kind == SafetyRecordKind.Corner)
                sum += cornerWeight;
            else
                sum += xWeight * XWeightMultiplier(entry.SessionKind);
        }
        return sum;
    }

    /// <summary>Per-400-record tier weights, newest-first; four times the window, one quarter the weights.</summary>
    private static (decimal Corner, decimal X) TierWeights(int index) => index switch
    {
        < 400 => (0.03m, -0.15m),
        < 800 => (0.01m, -0.05m),
        < 1200 => (0.005m, -0.025m),
        < 1600 => (0.004m, -0.02m),
        _ => (0.001m, -0.005m)
    };

    private static decimal XWeightMultiplier(SessionKind kind) =>
        kind == SessionKind.Qualifying ? 0.3m : 1m;

    /// <summary>Single-session base change, piecewise-linear in the effective x.</summary>
    private static decimal BaseChange(decimal effectiveX) => effectiveX switch
    {
        <= 9m => 0.2m * (9m - effectiveX) / 9m,
        < 17m => -0.1m * (effectiveX - 9m) / 8m,
        _ => -0.1m
    };

    private static decimal HistoryNormalized(ImmutableArray<SafetyHistoryEntry> window, decimal raw) =>
        window.IsEmpty ? 0.5m : Math.Clamp(raw, 0m, 20m) / 20m;

    private static decimal LicenseNormalized(LicenseGrade grade, decimal score) =>
        Math.Clamp((score - GradeOffset(grade)) / 5m, 0m, 1m);

    private static decimal GradeOffset(LicenseGrade grade) => grade switch
    {
        LicenseGrade.R => 2.4m,
        LicenseGrade.D => 1.4m,
        LicenseGrade.C => 0.4m,
        LicenseGrade.B => -0.6m,
        LicenseGrade.A => -1.6m,
        _ => throw new ArgumentOutOfRangeException(nameof(grade))
    };

    /// <summary>
    /// Applies the final change to the in-grade score, then repeatedly checks the promotion (>= 3,
    /// grade+1, -0.6) and demotion (<= 2, grade-1, +0.4) thresholds until the score falls back into
    /// range. R floors at grade R / score 0; A caps at grade A / score 5.
    /// </summary>
    private static (LicenseGrade Grade, decimal Score, int Steps) ApplyGradeChange(
        LicenseGrade grade,
        decimal score,
        decimal finalChange)
    {
        decimal s = score + finalChange;
        int steps = 0;

        while (true)
        {
            if (s >= 3m && grade < LicenseGrade.A)
            {
                grade = (LicenseGrade)((int)grade + 1);
                s -= 0.6m;
                steps += 1;
                continue;
            }
            if (s <= 2m && grade > LicenseGrade.R)
            {
                grade = (LicenseGrade)((int)grade - 1);
                s += 0.4m;
                steps -= 1;
                continue;
            }
            break;
        }

        s = Math.Clamp(s, 0m, 5m);
        return (grade, s, steps);
    }

    private static SessionFingerprint ComputeFingerprint(
        SessionSafetyFacts facts,
        ImmutableArray<SafetyRecord> records)
    {
        var sb = new StringBuilder(records.Length);
        foreach (var r in records)
            sb.Append(r.Kind == SafetyRecordKind.Corner ? 'C' : 'X');

        return new SessionFingerprint
        {
            Kind = facts.Kind,
            Source = facts.Source,
            RecordSequence = sb.ToString(),
            HasFinalDnf = facts.HasFinalDnf,
            IsPrivateQualifying = facts.IsPrivateQualifying
        };
    }
}
