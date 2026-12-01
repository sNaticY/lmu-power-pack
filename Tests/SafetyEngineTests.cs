using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

/// <summary>
/// Tests for <see cref="SafetyEngine"/> (offline safety-score / license-grade pure rules).
///
/// All arithmetic is decimal. The assertions use the current curve, distance scaling
/// and history correction, except when testing a previously settled session.
///
/// The engine settles typed, ordered facts (<see cref="SessionSafetyFacts"/>) into a new
/// 2000-record history window, a new license grade/in-grade score and structured numeric
/// diagnostics. It never extracts x, never infers corners, and never persists. Aggregate
/// (totals-only) input is structurally impossible: the ordered record list is the only input
/// surface, and the fingerprint preserves record ORDER (see Record_order_matters_for_fingerprint).
/// </summary>
public class SafetyEngineTests
{
    private static readonly ImmutableDictionary<SessionId, SettledSession> EmptyLedger =
        ImmutableDictionary<SessionId, SettledSession>.Empty;

    // --- helpers -------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Private_qualifying_scales_both_positive_and_negative_final_changes(bool penalty)
    {
        var facts = Facts(new("private-q"), SessionKind.Qualifying,
            new string('C', 66) + new string('X', penalty ? 60 : 0));
        var open = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
        var solo = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(),
            facts with { IsPrivateQualifying = true }, EmptyLedger));

        Assert.Equal(penalty, open.Diagnostics.FinalChange < 0);
        Assert.Equal(open.Diagnostics.FinalChange * 0.2m, solo.Diagnostics.FinalChange);
        Assert.Equal(2.5m + solo.Diagnostics.FinalChange, solo.State.GradeScore);
        Assert.Equal(open.State.History, solo.State.History);
        Assert.True(solo.Ledger[facts.SessionId].Fingerprint.IsPrivateQualifying);
        Assert.IsType<SafetySettlementResult.ConflictReplay>(SafetyEngine.Settle(solo.State, facts, solo.Ledger));
    }

    [Fact]
    public void Legacy_private_qualifying_replay_keeps_the_pre_discount_settlement()
    {
        var facts = Facts(new("legacy-private-q"), SessionKind.Qualifying, new string('C', 66));
        var old = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
        var original = old.Diagnostics with { RulesVersion = 2 };
        var ledger = old.Ledger.SetItem(facts.SessionId, old.Ledger[facts.SessionId] with { Diagnostics = original });
        var replay = Assert.IsType<SafetySettlementResult.AlreadySettled>(SafetyEngine.Settle(old.State,
            facts with { IsPrivateQualifying = true }, ledger));
        Assert.Equal(original, replay.Diagnostics);
        Assert.Equal(old.State.GradeScore, replay.State.GradeScore);
    }

    private static SessionSafetyFacts Facts(
        SessionId id,
        SessionKind kind,
        string records,
        bool dnf = false,
        FactSource source = FactSource.SyntheticFixture)
    {
        var list = new List<SafetyRecord>(records.Length);
        foreach (var c in records)
            list.Add(new SafetyRecord(c == 'X' ? SafetyRecordKind.X : SafetyRecordKind.Corner));
        return new SessionSafetyFacts
        {
            SessionId = id,
            Kind = kind,
            Records = list,
            HasFinalDnf = dnf,
            Source = source
        };
    }

    private static SafetyHistoryEntry Corner(SessionKind kind = SessionKind.Race) =>
        new(SafetyRecordKind.Corner, kind, FactSource.SyntheticFixture);

    private static SafetyHistoryEntry X(SessionKind kind = SessionKind.Race) =>
        new(SafetyRecordKind.X, kind, FactSource.SyntheticFixture);

    private static SafetyState State(LicenseGrade grade, decimal score, IReadOnlyList<SafetyHistoryEntry> history) =>
        new() { Grade = grade, GradeScore = score, History = history };

    /// <summary>Settles an empty-records race into a hand-built window and returns the raw history score.</summary>
    private static decimal RawScoreOfHistory(IReadOnlyList<SafetyHistoryEntry> history)
    {
        var state = State(LicenseGrade.R, 2.5m, history);
        var result = SafetyEngine.Settle(state, Facts(new SessionId("raw"), SessionKind.Race, ""), EmptyLedger);
        return Assert.IsType<SafetySettlementResult.Settled>(result).Diagnostics.RawHistoryScore;
    }

    /// <summary>Raw history score of a window containing only `count` race corners.</summary>
    private static decimal RawScoreOfCorners(int count)
    {
        var history = new List<SafetyHistoryEntry>(count);
        for (int i = 0; i < count; i++) history.Add(Corner());
        return RawScoreOfHistory(history);
    }

    /// <summary>
    /// Raw history score of a window with `totalCount` entries where a single x sits at `index`
    /// and every other entry is a race corner.
    /// </summary>
    private static decimal RawScoreWithSingleXAt(int index, int totalCount, SessionKind xKind = SessionKind.Race)
    {
        var history = new List<SafetyHistoryEntry>(totalCount);
        for (int i = 0; i < totalCount; i++)
            history.Add(i == index ? X(xKind) : Corner());
        return RawScoreOfHistory(history);
    }

    private static decimal LicenseNorm(LicenseGrade grade, decimal score) =>
        Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(
                State(grade, score, Array.Empty<SafetyHistoryEntry>()),
                Facts(new SessionId("ln"), SessionKind.Race, ""),
                EmptyLedger))
            .Diagnostics.LicenseNormalized;

    private static (LicenseGrade Grade, decimal Score, int Steps) Apply(SafetyState state, SessionSafetyFacts facts)
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(state, facts, EmptyLedger));
        return (result.State.Grade, result.State.GradeScore, result.Diagnostics.GradeSteps);
    }

    // --- §6 history window: truncation, tiers, clamps ------------------------

    [Fact]
    public void History_truncates_to_2000_keeping_newest()
    {
        var history = new List<SafetyHistoryEntry>(2000);
        for (int i = 0; i < 1999; i++) history.Add(Corner());
        history.Add(X()); // oldest entry: a single race x
        var state = State(LicenseGrade.R, 2.5m, history);

        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("t1"), SessionKind.Race, "C"), EmptyLedger));

        Assert.Equal(2000, result.State.History.Count);
        Assert.Equal(1, result.Diagnostics.DroppedRecordCount);
        Assert.DoesNotContain(result.State.History, e => e.Kind == SafetyRecordKind.X);
        Assert.Equal(SafetyRecordKind.Corner, result.State.History[0].Kind); // newest is the new corner
    }

    [Fact]
    public void First_two_corners_are_both_in_the_newest_tier()
    {
        // index 0 and index 1 are both tier 1 (+0.03 each).
        Assert.Equal(0.03m, RawScoreOfCorners(1));
        Assert.Equal(0.06m, RawScoreOfCorners(2));
    }

    public static IEnumerable<object[]> CornerTierBoundaries()
    {
        yield return new object[] { 400, 12.0m };
        yield return new object[] { 401, 12.01m };
        yield return new object[] { 800, 16.0m };
        yield return new object[] { 801, 16.005m };
        yield return new object[] { 1200, 18.0m };
        yield return new object[] { 1201, 18.004m };
        yield return new object[] { 1600, 19.6m };
        yield return new object[] { 1601, 19.601m };
        yield return new object[] { 2000, 20.0m };
    }

    [Theory]
    [MemberData(nameof(CornerTierBoundaries))]
    public void Corner_tier_boundaries_migrate_weights(int corners, decimal expectedRaw)
    {
        Assert.Equal(expectedRaw, RawScoreOfCorners(corners));
    }

    public static IEnumerable<object[]> XTierBoundaryCases()
    {
        yield return new object[] { 400, 11.95m };
        yield return new object[] { 800, 15.975m };
        yield return new object[] { 1200, 17.98m };
        yield return new object[] { 1600, 19.595m };
    }

    [Theory]
    [MemberData(nameof(XTierBoundaryCases))]
    public void X_tier_weight_at_boundaries(int index, decimal expectedRaw)
    {
        // A single isolated race x at `index`; the raw score encodes its exact tier weight.
        Assert.Equal(expectedRaw, RawScoreWithSingleXAt(index, index + 1));
    }

    [Fact]
    public void Qualifying_x_tier_weight_is_scaled_0_3_at_boundary()
    {
        Assert.Equal(15.9925m, RawScoreWithSingleXAt(800, 801, SessionKind.Qualifying));
        Assert.Equal(11.985m, RawScoreWithSingleXAt(400, 401, SessionKind.Qualifying));
    }

    [Fact]
    public void Full_2000_corner_window_scores_20_and_normalizes_to_1()
    {
        var history = new List<SafetyHistoryEntry>(2000);
        for (int i = 0; i < 2000; i++) history.Add(Corner());
        var state = State(LicenseGrade.R, 2.5m, history);

        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("c2000"), SessionKind.Race, ""), EmptyLedger));

        Assert.Equal(20m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(1m, result.Diagnostics.HistoryNormalized);
        Assert.Equal(2000, result.State.History.Count);
    }

    [Fact]
    public void Empty_window_normalizes_to_0_5()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("e0"), SessionKind.Race, ""), EmptyLedger));

        Assert.Equal(0m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(0.5m, result.Diagnostics.HistoryNormalized);
    }

    [Fact]
    public void History_normalized_clamps_negative_raw_to_0()
    {
        // A single race x yields raw -0.15; normalization clamps to 0.
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(
                State(LicenseGrade.R, 2.5m, new[] { X() }),
                Facts(new SessionId("cl0"), SessionKind.Race, ""),
                EmptyLedger));

        Assert.Equal(-0.15m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(0m, result.Diagnostics.HistoryNormalized);
    }

    // --- §6 mixed kinds / x weighting ----------------------------------------

    [Fact]
    public void Qualifying_x_are_weighted_0_3_while_corners_are_full()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("q1"), SessionKind.Qualifying, "CXX"), EmptyLedger));

        Assert.Equal(2, result.Diagnostics.ActualX);
        Assert.Equal(1, result.Diagnostics.AddedCornerCount);
        Assert.Equal(2, result.Diagnostics.AddedXCount);
        Assert.Equal(0.6m, result.Diagnostics.EffectiveX);     // 2 * 0.3
        Assert.Equal(0.2m * 8.4m / 9m, result.Diagnostics.BaseChange);
        // Window (newest-first): X(-0.045), X(-0.045), C(+0.03) => -0.06
        Assert.Equal(-0.06m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(3, result.State.History.Count);
    }

    [Fact]
    public void Race_x_are_weighted_1()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("r1"), SessionKind.Race, "X"), EmptyLedger));

        Assert.Equal(1m, result.Diagnostics.EffectiveX);
        Assert.Equal(0.2m * 8m / 9m, result.Diagnostics.BaseChange);
        Assert.Equal(-0.15m, result.Diagnostics.RawHistoryScore);
    }

    // --- §6 piecewise base change --------------------------------------------

    public static IEnumerable<object[]> BaseChangeCases()
    {
        yield return new object[] { "", 0.2m };                                  // 0x
        yield return new object[] { "XXXX", 0.2m * 5m / 9m };                     // interpolation
        yield return new object[] { new string('X', 9), 0m };                     // 9x
        yield return new object[] { new string('X', 12), -0.0375m };              // interpolation
        yield return new object[] { new string('X', 17), -0.1m };                // 17x
        yield return new object[] { new string('X', 25), -0.1m };                // >17x capped
    }

    [Theory]
    [MemberData(nameof(BaseChangeCases))]
    public void Base_change_follows_piecewise_curve(string records, decimal expectedBase)
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("b"), SessionKind.Race, records), EmptyLedger));
        Assert.Equal(expectedBase, result.Diagnostics.BaseChange);
    }

    [Fact]
    public void Long_races_discount_incidents_in_the_base_curve_and_keep_the_full_dnf_penalty()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(),
            Facts(new("long-race"), SessionKind.Race, new string('C', 200) + new string('X', 8), dnf: true),
            EmptyLedger));

        Assert.Equal(12, result.Diagnostics.AddedXCount);
        Assert.Equal(8m, result.Diagnostics.EffectiveX);
        Assert.Equal(0.2m / 9m, result.Diagnostics.BaseChange);
    }

    [Fact]
    public void Qualifying_base_uses_scaled_x_and_is_not_scaled_again()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("q"), SessionKind.Qualifying, new string('X', 8)), EmptyLedger));

        Assert.Equal(2.4m, result.Diagnostics.EffectiveX);   // 8 * 0.3
        Assert.Equal(0.2m * 6.6m / 9m, result.Diagnostics.BaseChange);
    }

    // --- §6 license normalization / grade offsets & clamps -------------------

    public static IEnumerable<object[]> LicenseNormCases()
    {
        yield return new object[] { LicenseGrade.R, 2.4m, 0m };    // R offset zero point
        yield return new object[] { LicenseGrade.D, 1.4m, 0m };    // D offset zero point
        yield return new object[] { LicenseGrade.C, 0.4m, 0m };    // C offset zero point
        yield return new object[] { LicenseGrade.B, 0m, 0.12m };   // B offset -0.6: (0 - (-0.6))/5
        yield return new object[] { LicenseGrade.A, 0m, 0.32m };   // A offset -1.6: (0 - (-1.6))/5
        yield return new object[] { LicenseGrade.R, 2.5m, 0.02m }; // start score
        yield return new object[] { LicenseGrade.R, 0m, 0m };      // lower clamp
        yield return new object[] { LicenseGrade.A, 5m, 1m };      // upper clamp
        yield return new object[] { LicenseGrade.A, 2.4m, 0.8m };  // mid value
    }

    [Theory]
    [MemberData(nameof(LicenseNormCases))]
    public void License_normalized_uses_offset_and_clamps(LicenseGrade grade, decimal score, decimal expected)
    {
        Assert.Equal(expected, LicenseNorm(grade, score));
    }

    [Fact]
    public void Final_change_is_base_plus_0_10_times_history_minus_license()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("f1"), SessionKind.Race, new string('C', 50)), EmptyLedger));

        // Full participation: base = 0.2, historyNorm = 1.5/20, licenseNorm = 0.02.
        Assert.Equal(0.2m, result.Diagnostics.BaseChange);
        Assert.Equal(0.075m, result.Diagnostics.HistoryNormalized);
        Assert.Equal(0.02m, result.Diagnostics.LicenseNormalized);
        Assert.Equal(0.2055m, result.Diagnostics.FinalChange);
        Assert.Equal(2.7055m, result.State.GradeScore);
    }

    [Theory]
    [InlineData(SessionKind.Qualifying, 0, "0")]
    [InlineData(SessionKind.Race, 25, "0.100875")]
    [InlineData(SessionKind.Race, 50, "0.2055")]
    [InlineData(SessionKind.Qualifying, 66, "0.2079")]
    public void Positive_gain_scales_with_completed_corners_up_to_50(SessionKind kind, int corners, string expected)
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(),
            Facts(new SessionId("participation"), kind, new string('C', corners)), EmptyLedger));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), result.Diagnostics.FinalChange);
        Assert.Equal(SafetyEngine.CurrentRulesVersion, result.Diagnostics.RulesVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public void Short_sessions_do_not_discount_negative_safety_changes(int corners)
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(),
            Facts(new SessionId("penalty"), SessionKind.Race, new string('C', corners) + new string('X', 17)), EmptyLedger));
        Assert.Equal(-0.102m, result.Diagnostics.FinalChange);
    }

    [Fact]
    public void Legacy_settlement_replay_keeps_its_original_gain_and_diagnostics()
    {
        var facts = Facts(new SessionId("legacy-q"), SessionKind.Qualifying, "");
        var current = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
        var legacyDiagnostics = current.Diagnostics with { RulesVersion = null, FinalChange = 0.124m };
        var json = System.Text.Json.JsonSerializer.Serialize(legacyDiagnostics);
        Assert.DoesNotContain("RulesVersion", json);
        var storedDiagnostics = System.Text.Json.JsonSerializer.Deserialize<SafetyDiagnostics>(json)!;
        var legacyLedger = current.Ledger.SetItem(facts.SessionId, current.Ledger[facts.SessionId] with { Diagnostics = storedDiagnostics });
        var legacyState = SafetyState.New() with { GradeScore = 2.624m };

        var replay = Assert.IsType<SafetySettlementResult.AlreadySettled>(SafetyEngine.Settle(legacyState, facts, legacyLedger));

        Assert.Equal(0.124m, replay.Diagnostics.FinalChange);
        Assert.Null(replay.Diagnostics.RulesVersion);
        Assert.Equal(2.624m, replay.State.GradeScore);
    }

    // --- §6 promotion / demotion ---------------------------------------------

    [Fact]
    public void Reaching_3_promotes_and_subtracts_0_6()
    {
        var state = State(LicenseGrade.R, 2.95m, Array.Empty<SafetyHistoryEntry>());
        var (grade, score, steps) = Apply(state, Facts(new SessionId("p1"), SessionKind.Race, new string('C', 50)));
        Assert.Equal(LicenseGrade.D, grade);
        Assert.Equal(2.5465m, score);
        Assert.Equal(1, steps);
    }

    [Fact]
    public void Falling_to_2_demotes_and_adds_0_4()
    {
        var state = State(LicenseGrade.D, 2.05m, Array.Empty<SafetyHistoryEntry>());
        var (grade, score, steps) = Apply(state, Facts(new SessionId("d1"), SessionKind.Race, new string('X', 17)));
        Assert.Equal(LicenseGrade.R, grade);
        // The 17 x records also enter the history window (raw -2.55 -> historyNorm 0), so
        // Final change is -0.113 and the demotion adds 0.4 to the score in the new grade.
        Assert.Equal(2.337m, score);
        Assert.Equal(-1, steps);
    }

    [Fact]
    public void Multiple_promotion_thresholds_are_checked_in_a_loop()
    {
        // Start with an out-of-range score to exercise successive promotions in one settlement.
        var state = State(LicenseGrade.R, 3.6m, Array.Empty<SafetyHistoryEntry>());
        var (grade, score, steps) = Apply(state, Facts(new SessionId("m1"), SessionKind.Race, new string('C', 50)));
        Assert.Equal(LicenseGrade.C, grade);
        Assert.Equal(2.5835m, score);
        Assert.Equal(2, steps);
    }

    [Fact]
    public void Multiple_demotion_thresholds_are_checked_in_a_loop()
    {
        var state = State(LicenseGrade.B, 1.0m, Array.Empty<SafetyHistoryEntry>());
        var (grade, score, steps) = Apply(state, Facts(new SessionId("m2"), SessionKind.Race, new string('C', 50)));
        Assert.Equal(LicenseGrade.R, grade);
        Assert.Equal(2.3755m, score);
        Assert.Equal(-3, steps);
    }

    [Fact]
    public void R_does_not_demote_below_0()
    {
        var state = State(LicenseGrade.R, 0m, Array.Empty<SafetyHistoryEntry>());
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("rf"), SessionKind.Race, new string('X', 17)), EmptyLedger));

        Assert.Equal(LicenseGrade.R, result.State.Grade);
        Assert.Equal(0m, result.State.GradeScore);
        Assert.Equal(0, result.Diagnostics.GradeSteps);
    }

    [Fact]
    public void A_does_not_promote_above_5()
    {
        var state = State(LicenseGrade.A, 5m, Array.Empty<SafetyHistoryEntry>());
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("ac"), SessionKind.Race, new string('C', 50)), EmptyLedger));

        Assert.Equal(LicenseGrade.A, result.State.Grade);
        Assert.Equal(5m, result.State.GradeScore);
        Assert.Equal(0, result.Diagnostics.GradeSteps);
    }

    [Fact]
    public void New_career_starts_at_R_2_5()
    {
        var state = SafetyState.New();
        Assert.Equal(LicenseGrade.R, state.Grade);
        Assert.Equal(2.5m, state.GradeScore);
        Assert.Empty(state.History);
    }

    // --- §6 DNF --------------------------------------------------------------

    [Fact]
    public void Final_dnf_adds_4x_to_total_and_history_once()
    {
        var facts = Facts(new SessionId("dnf1"), SessionKind.Race, "C", dnf: true);
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));

        Assert.Equal(0, first.Diagnostics.ActualX);
        Assert.Equal(4, first.Diagnostics.DnfExtraX);
        Assert.Equal(4, first.Diagnostics.TotalX);
        Assert.Equal(4m, first.Diagnostics.EffectiveX);
        Assert.Equal(0.2m * 5m / 9m, first.Diagnostics.BaseChange);
        Assert.Equal(1, first.Diagnostics.AddedCornerCount);
        Assert.Equal(4, first.Diagnostics.AddedXCount);
        Assert.Equal(5, first.State.History.Count);
        // The 4 DNF x sit at the newest end (indices 0..3), ahead of the actual corner.
        Assert.Equal(SafetyRecordKind.X, first.State.History[0].Kind);
        Assert.Equal(SafetyRecordKind.X, first.State.History[3].Kind);
        Assert.Equal(SafetyRecordKind.Corner, first.State.History[4].Kind);

        // Replay with the same SessionId + fingerprint is idempotent: no second +4x.
        var replay = Assert.IsType<SafetySettlementResult.AlreadySettled>(
            SafetyEngine.Settle(first.State, facts, first.Ledger));
        Assert.Equal(4, replay.Diagnostics.DnfExtraX);
        Assert.Equal(5, replay.State.History.Count);
        Assert.Single(replay.Ledger);
    }

    [Fact]
    public void Dnf_extra_x_land_at_newest_end_crossing_a_400_tier()
    {
        // Four newest DNF x push the last four session corners into the next 400-record tier.
        var history = new List<SafetyHistoryEntry>(396);
        for (int i = 0; i < 396; i++) history.Add(Corner());
        var state = State(LicenseGrade.R, 2.5m, history);

        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("dnf2"), SessionKind.Race, new string('C', 400), dnf: true), EmptyLedger));

        // 4*(-0.15) + 396*0.03 + 400*0.01 = 15.28.
        Assert.Equal(15.28m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(800, result.State.History.Count);
    }

    [Fact]
    public void Qualifying_dnf_crossing_boundary_weights_extra_x_0_3_and_affects_older_records()
    {
        // Same boundary as Race; qualifying x have a 0.3 weight.
        var history = new List<SafetyHistoryEntry>(396);
        for (int i = 0; i < 396; i++) history.Add(Corner());
        var state = State(LicenseGrade.R, 2.5m, history);

        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, Facts(new SessionId("dnfq2"), SessionKind.Qualifying, new string('C', 400), dnf: true), EmptyLedger));

        // 4*(-0.045) + 396*0.03 + 400*0.01 = 15.7.
        Assert.Equal(15.7m, result.Diagnostics.RawHistoryScore);
        Assert.Equal(4, result.Diagnostics.DnfExtraX);
        Assert.Equal(1.2m, result.Diagnostics.EffectiveX); // 4 * 0.3
        Assert.Equal(800, result.State.History.Count);
    }

    [Fact]
    public void Qualifying_dnf_extra_x_are_weighted_0_3()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("dnfq"), SessionKind.Qualifying, "C", dnf: true), EmptyLedger));

        Assert.Equal(4, result.Diagnostics.DnfExtraX);
        Assert.Equal(1.2m, result.Diagnostics.EffectiveX);   // 4 * 0.3
        Assert.Equal(0.2m * 7.8m / 9m, result.Diagnostics.BaseChange);
        // 4 qualifying x (-0.045) + 1 corner (+0.03) = -0.15
        Assert.Equal(-0.15m, result.Diagnostics.RawHistoryScore);
    }

    // --- §6 practice ---------------------------------------------------------

    [Fact]
    public void Practice_is_ignored_zero_change_no_history()
    {
        var state = SafetyState.New();
        var result = Assert.IsType<SafetySettlementResult.PracticeIgnored>(
            SafetyEngine.Settle(state, Facts(new SessionId("pr1"), SessionKind.Practice, "CCXXX", dnf: true), EmptyLedger));

        Assert.Equal(LicenseGrade.R, result.State.Grade);
        Assert.Equal(2.5m, result.State.GradeScore);
        Assert.Empty(result.State.History);
        Assert.Empty(result.Ledger);
    }

    // --- §6 idempotency / fingerprint ----------------------------------------

    [Fact]
    public void Replaying_same_session_is_idempotent()
    {
        var facts = Facts(new SessionId("s1"), SessionKind.Race, "CCX");
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));

        var replay = Assert.IsType<SafetySettlementResult.AlreadySettled>(
            SafetyEngine.Settle(first.State, facts, first.Ledger));

        // Rebuilds an immutable snapshot carrying the same values; nothing is re-entered.
        Assert.Equal(first.State.Grade, replay.State.Grade);
        Assert.Equal(first.State.GradeScore, replay.State.GradeScore);
        Assert.Equal(first.Diagnostics, replay.Diagnostics);
        Assert.Equal(3, replay.State.History.Count);
        Assert.Single(replay.Ledger);
    }

    [Fact]
    public void Replay_after_intervening_newer_session_preserves_latest_state_and_returns_first_diagnostics()
    {
        var oldFacts = Facts(new SessionId("old"), SessionKind.Race, "C");
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), oldFacts, EmptyLedger));

        // A newer session settles afterwards.
        var newer = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("new"), SessionKind.Race, "XX"), first.Ledger));
        Assert.Equal(2, newer.Ledger.Count);
        Assert.Equal(3, newer.State.History.Count);

        // Replaying the OLD SessionId must return the first diagnostics but leave the newer state,
        // window and ledger untouched (no duplicate entry for "old").
        var replay = Assert.IsType<SafetySettlementResult.AlreadySettled>(
            SafetyEngine.Settle(newer.State, oldFacts, newer.Ledger));

        Assert.Equal(first.Diagnostics, replay.Diagnostics);
        Assert.Equal(newer.State.Grade, replay.State.Grade);
        Assert.Equal(newer.State.GradeScore, replay.State.GradeScore);
        Assert.Equal(3, replay.State.History.Count);                       // newer session's records still present
        Assert.Equal(SafetyRecordKind.X, replay.State.History[0].Kind);    // newest is still "new"'s x
        Assert.Equal(2, replay.Ledger.Count);                              // no re-add / duplicate
    }

    [Fact]
    public void Same_session_with_different_records_is_conflict_replay()
    {
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("s2"), SessionKind.Race, "C"), EmptyLedger));

        var conflict = Assert.IsType<SafetySettlementResult.ConflictReplay>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("s2"), SessionKind.Race, "CC"), first.Ledger));
        Assert.Equal(new SessionId("s2"), conflict.SessionId);
    }

    [Fact]
    public void Record_order_matters_for_fingerprint()
    {
        // Same multiset of facts, different order => different record sequence => conflict
        // (aggregate totals would collapse this to the same value; the fingerprint must not).
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("s6"), SessionKind.Race, "CX"), EmptyLedger));

        var conflict = Assert.IsType<SafetySettlementResult.ConflictReplay>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("s6"), SessionKind.Race, "XC"), first.Ledger));
        Assert.Equal(new SessionId("s6"), conflict.SessionId);
    }

    [Fact]
    public void Same_session_with_different_dnf_flag_is_conflict()
    {
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("s3"), SessionKind.Race, "C", dnf: false), EmptyLedger));

        Assert.IsType<SafetySettlementResult.ConflictReplay>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("s3"), SessionKind.Race, "C", dnf: true), first.Ledger));
    }

    [Fact]
    public void Same_session_with_different_kind_is_conflict()
    {
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("s4"), SessionKind.Race, "C"), EmptyLedger));

        Assert.IsType<SafetySettlementResult.ConflictReplay>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("s4"), SessionKind.Qualifying, "C"), first.Ledger));
    }

    [Fact]
    public void Same_session_with_different_source_is_conflict()
    {
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("s5"), SessionKind.Race, "C"), EmptyLedger));

        Assert.IsType<SafetySettlementResult.ConflictReplay>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("s5"), SessionKind.Race, "C", source: FactSource.VerifiedLmu), first.Ledger));
    }

    [Fact]
    public void Mixing_fixture_and_verified_source_is_refused_via_history()
    {
        // The first settlement establishes the career's provenance as SyntheticFixture (its history
        // entry carries that source).
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("a"), SessionKind.Race, "C"), EmptyLedger));

        // A different, not-yet-settled session carrying verified LMU facts is refused (fail-closed),
        // never silently mixed into the same career's history.
        var mixed = Assert.IsType<SafetySettlementResult.MixedSource>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("b"), SessionKind.Race, "C", source: FactSource.VerifiedLmu), first.Ledger));

        Assert.Equal(FactSource.SyntheticFixture, mixed.ExistingSource);
        Assert.Equal(FactSource.VerifiedLmu, mixed.IncomingSource);
    }

    [Fact]
    public void Mixing_fixture_into_verified_career_is_refused()
    {
        // Reverse direction: an established VerifiedLmu career refuses synthetic fixture facts.
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("a"), SessionKind.Race, "C", source: FactSource.VerifiedLmu), EmptyLedger));

        var mixed = Assert.IsType<SafetySettlementResult.MixedSource>(
            SafetyEngine.Settle(first.State, Facts(new SessionId("b"), SessionKind.Race, "C"), first.Ledger));

        Assert.Equal(FactSource.VerifiedLmu, mixed.ExistingSource);
        Assert.Equal(FactSource.SyntheticFixture, mixed.IncomingSource);
    }

    [Fact]
    public void Mixing_source_is_refused_via_ledger_even_when_history_is_empty()
    {
        // Establish a fixture-sourced career; the ledger is the durable record of provenance.
        var first = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("a"), SessionKind.Race, "C"), EmptyLedger));

        // The history window has been evicted (empty), but the ledger still records the established
        // source — a verified-LMU session must still be refused.
        var mixed = Assert.IsType<SafetySettlementResult.MixedSource>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("b"), SessionKind.Race, "C", source: FactSource.VerifiedLmu), first.Ledger));

        Assert.Equal(FactSource.SyntheticFixture, mixed.ExistingSource);
        Assert.Equal(FactSource.VerifiedLmu, mixed.IncomingSource);
    }

    // --- §6 malformed / fail-closed ------------------------------------------

    [Fact]
    public void Null_facts_are_rejected()
    {
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(SafetyState.New(), null!, EmptyLedger));
    }

    [Fact]
    public void Null_records_are_rejected()
    {
        var facts = new SessionSafetyFacts
        {
            SessionId = new SessionId("x"),
            Kind = SessionKind.Race,
            Records = null!,
            HasFinalDnf = false,
            Source = FactSource.SyntheticFixture
        };
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
    }

    [Fact]
    public void Null_state_is_rejected()
    {
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(null!, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger));
    }

    [Fact]
    public void Null_ledger_is_rejected()
    {
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("x"), SessionKind.Race, "C"), null!));
    }

    [Fact]
    public void Unknown_session_kind_is_rejected()
    {
        var result = SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("x"), (SessionKind)99, "C"), EmptyLedger);
        var invalid = Assert.IsType<SafetySettlementResult.Invalid>(result);
        Assert.Contains("kind", invalid.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unknown_fact_source_is_rejected()
    {
        var facts = new SessionSafetyFacts
        {
            SessionId = new SessionId("x"),
            Kind = SessionKind.Race,
            Records = new[] { new SafetyRecord(SafetyRecordKind.Corner) },
            HasFinalDnf = false,
            Source = (FactSource)99
        };
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
    }

    [Fact]
    public void Unknown_record_kind_in_facts_is_rejected()
    {
        var facts = new SessionSafetyFacts
        {
            SessionId = new SessionId("x"),
            Kind = SessionKind.Race,
            Records = new[] { new SafetyRecord((SafetyRecordKind)99) },
            HasFinalDnf = false,
            Source = FactSource.SyntheticFixture
        };
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(SafetyState.New(), facts, EmptyLedger));
    }

    [Fact]
    public void History_with_unknown_record_kind_is_rejected()
    {
        var state = State(LicenseGrade.R, 2.5m, new[]
        {
            new SafetyHistoryEntry((SafetyRecordKind)99, SessionKind.Race, FactSource.SyntheticFixture)
        });
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(state, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger));
    }

    [Fact]
    public void History_with_practice_session_kind_is_rejected()
    {
        var state = State(LicenseGrade.R, 2.5m, new[]
        {
            new SafetyHistoryEntry(SafetyRecordKind.Corner, SessionKind.Practice, FactSource.SyntheticFixture)
        });
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(state, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger));
    }

    [Fact]
    public void History_with_unknown_source_is_rejected()
    {
        var state = State(LicenseGrade.R, 2.5m, new[]
        {
            new SafetyHistoryEntry(SafetyRecordKind.Corner, SessionKind.Race, (FactSource)99)
        });
        Assert.IsType<SafetySettlementResult.Invalid>(
            SafetyEngine.Settle(state, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger));
    }

    [Fact]
    public void Empty_session_id_is_rejected()
    {
        var result = SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId(""), SessionKind.Race, "C"), EmptyLedger);
        Assert.IsType<SafetySettlementResult.Invalid>(result);
    }

    [Fact]
    public void License_score_outside_0_to_5_is_rejected()
    {
        var state = State(LicenseGrade.R, 5.5m, Array.Empty<SafetyHistoryEntry>());
        var result = SafetyEngine.Settle(state, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger);
        Assert.IsType<SafetySettlementResult.Invalid>(result);
    }

    [Fact]
    public void Oversized_history_window_is_rejected()
    {
        var history = new List<SafetyHistoryEntry>(2001);
        for (int i = 0; i < 2001; i++) history.Add(Corner());
        var state = State(LicenseGrade.R, 2.5m, history);
        var result = SafetyEngine.Settle(state, Facts(new SessionId("x"), SessionKind.Race, "C"), EmptyLedger);
        Assert.IsType<SafetySettlementResult.Invalid>(result);
    }

    // --- §6 immutability: snapshots are isolated from caller mutation -------------

    [Fact]
    public void Settle_snapshots_input_and_ignores_later_caller_mutation()
    {
        var inputHistory = new List<SafetyHistoryEntry> { Corner() };
        var state = State(LicenseGrade.R, 2.5m, inputHistory);

        var inputRecords = new List<SafetyRecord> { new(SafetyRecordKind.Corner) };
        var facts = new SessionSafetyFacts
        {
            SessionId = new SessionId("i2"),
            Kind = SessionKind.Race,
            Records = inputRecords,
            HasFinalDnf = false,
            Source = FactSource.SyntheticFixture
        };

        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(state, facts, EmptyLedger));
        Assert.Equal(2, result.State.History.Count); // 1 new corner + 1 old corner

        // Mutate the caller's original lists after settling; the returned state must be unaffected.
        inputHistory.Clear();
        inputRecords.Clear();
        inputRecords.Add(new SafetyRecord(SafetyRecordKind.X));

        Assert.Equal(2, result.State.History.Count);
        Assert.Equal(SafetyRecordKind.Corner, result.State.History[0].Kind);
        Assert.Equal(SafetyRecordKind.Corner, result.State.History[1].Kind);
        Assert.Equal(0, result.Diagnostics.ActualX);
        Assert.Equal(1, result.Diagnostics.AddedCornerCount);
    }

    [Fact]
    public void Returned_history_is_immutable()
    {
        var result = Assert.IsType<SafetySettlementResult.Settled>(
            SafetyEngine.Settle(SafetyState.New(), Facts(new SessionId("i1"), SessionKind.Race, "CC"), EmptyLedger));

        var history = result.State.History;
        Assert.NotEmpty(history);

        // The typed surface is IReadOnlyList (no mutators); the engine's ImmutableArray also refuses
        // mutation even when reached through the mutable IList<T> interface.
        var list = Assert.IsAssignableFrom<IList<SafetyHistoryEntry>>(history);
        Assert.Throws<NotSupportedException>(() =>
            list[0] = new SafetyHistoryEntry(SafetyRecordKind.Corner, SessionKind.Race, FactSource.SyntheticFixture));
        Assert.Throws<NotSupportedException>(() =>
            list.Add(new SafetyHistoryEntry(SafetyRecordKind.Corner, SessionKind.Race, FactSource.SyntheticFixture)));
    }
}
