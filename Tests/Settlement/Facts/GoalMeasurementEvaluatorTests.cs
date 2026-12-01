using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Facts;

public sealed class GoalMeasurementEvaluatorTests
{
    private static readonly StableGoalId Goal = new("measurement");
    private static readonly GoalEvidenceReference Evidence = new(new string('B', 64), 4321);

    private static GoalDefinition Definition(GoalPredicate predicate) =>
        new(Goal, "Measurement", 1, predicate);

    private static OfficialVerifiedGoalFacts Facts(
        int? grid = 4,
        int? incidents = 0,
        int? penalties = 0,
        int? pitStops = 0,
        double? fuel = 0.1,
        double? virtualEnergy = 0.2,
        params (int Sector, double? Player, double? Class, bool Complete)[] sectors)
    {
        var observed = sectors.Length == 0
            ? new[]
            {
                (Sector: 1, Player: (double?)10, Class: (double?)9, Complete: true),
                (Sector: 2, Player: (double?)20, Class: (double?)20, Complete: true),
                (Sector: 3, Player: (double?)30, Class: (double?)29, Complete: true)
            }
            : sectors;
        return new OfficialVerifiedGoalFacts(
            OfficialVerifiedGoalFacts.GoalFactsVersion,
            grid,
            observed.Select(s => new OfficialVerifiedGoalSector(s.Sector, s.Player, s.Class, s.Complete))
                .ToImmutableArray(),
            incidents,
            penalties,
            pitStops,
            fuel,
            virtualEnergy);
    }

    private static GoalEvaluationFacts RaceFacts(OfficialVerifiedGoalFacts? goalFacts, string? status = "Finished Normally",
        int? classPosition = 2, bool ready = true) =>
        new(SessionKind.Race, status, classPosition, ready, [Evidence], GoalFacts: goalFacts);

    private static OfficialVerifiedGoalFacts WithTelemetry(TelemetryGoalProof proof) =>
        Facts() with { Telemetry = proof };

    private static TelemetryGoalProof Proof(int provenOvertakes = 1, bool overtakesDecisive = true,
        params (string GoalId, double MaximumGapSeconds, double ProvenDurationSeconds, bool Decisive)[] following) =>
        new(TelemetryGoalProof.CurrentVersion,
            new TelemetryBinding("career", "event", "attempt", "stage", "session", SessionKind.Race,
                "run", 1, new string('A', 64)),
            "execution", "recording", new string('C', 64), 10, new string('D', 64), 20, true,
            provenOvertakes, overtakesDecisive,
            following.OrderBy(item => item.GoalId, StringComparer.Ordinal)
                .Select(item => new TelemetryGoalFollowing(item.GoalId, item.MaximumGapSeconds,
                    item.ProvenDurationSeconds, item.Decisive))
                .ToImmutableArray());

    private static GoalEvaluation Single(GoalPredicate predicate, GoalEvaluationFacts facts) =>
        Assert.Single(GoalEvaluator.Evaluate([Definition(predicate)], facts).Goals);

    [Fact]
    public void Pit_count_uses_XML_while_service_goals_require_complete_telemetry_and_a_finish()
    {
        Assert.Equal(GoalEvaluationStatus.Met, Single(GoalPredicate.PitStopsAtLeast(2), RaceFacts(Facts(pitStops: 2))).Status);
        Assert.Equal(GoalEvaluationStatus.Unknown, Single(GoalPredicate.PitStopsAtLeast(2), RaceFacts(Facts(pitStops: null))).Status);
        var proof = Proof() with { Services = new(1, 2, 1, 1, true) };
        foreach (var p in new[] { GoalPredicate.RefuellingStopsAtLeast(1), GoalPredicate.TyreChangesAtLeast(2),
            GoalPredicate.WetTyreChangesAtLeast(1), GoalPredicate.DryTyreChangesAtLeast(1), GoalPredicate.StartedOnWetTyres() })
        {
            Assert.True(p.IsSupported);
            Assert.False((p with { ClassPosition = 1 }).IsSupported);
            Assert.Equal(GoalEvaluationStatus.Met, Single(p, RaceFacts(WithTelemetry(proof))).Status);
            Assert.Equal(GoalEvaluationStatus.NotMet, Single(p, RaceFacts(WithTelemetry(proof), "DNF")).Status);
            var missing = GoalEvaluator.Evaluate([Definition(p)], RaceFacts(Facts()));
            Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(missing.Goals).Status);
            Assert.False(missing.HasBlockingUnknown);
        }
        Assert.Equal(GoalEvaluationStatus.Unknown, Single(GoalPredicate.RefuellingStopsAtLeast(2), RaceFacts(WithTelemetry(proof))).Status);
        Assert.False(GoalPredicate.PitStopsAtLeast(0).IsSupported);
        Assert.False((GoalPredicate.Finished() with { MinimumCount = 1 }).IsSupported);
    }

    [Fact]
    public void New_kinds_accept_only_their_own_parameter_subsets()
    {
        Assert.True(GoalPredicate.ClassGridPositionAtMost(3).IsSupported);
        Assert.True(GoalPredicate.ClassFastestSector(2).IsSupported);
        Assert.True(GoalPredicate.ClassAnyFastestSector().IsSupported);
        Assert.True(GoalPredicate.OvertakesAtLeast(1).IsSupported);
        Assert.True(GoalPredicate.ZeroIncidents().IsSupported);
        Assert.True(GoalPredicate.ZeroReceivedPenalties().IsSupported);
        Assert.True(GoalPredicate.ZeroPitStops().IsSupported);
        Assert.True(GoalPredicate.FinishFuelFractionBelow(0.1).IsSupported);
        Assert.True(GoalPredicate.FinishVirtualEnergyFractionBelow(1).IsSupported);
        Assert.True(GoalPredicate.ContinuousFollowing(1.5, 10).IsSupported);

        Assert.False(new GoalPredicate(1, GoalPredicateKind.ClassGridPositionAtMost, GoalClassScope.GT3).IsSupported);
        Assert.False(GoalPredicate.ClassFastestSector(0).IsSupported);
        Assert.False(GoalPredicate.ClassFastestSector(4).IsSupported);
        Assert.False(GoalPredicate.OvertakesAtLeast(0).IsSupported);
        Assert.False(GoalPredicate.FinishFuelFractionBelow(0).IsSupported);
        Assert.False(GoalPredicate.FinishFuelFractionBelow(1.01).IsSupported);
        Assert.False(GoalPredicate.ContinuousFollowing(0, 10).IsSupported);
        Assert.False(GoalPredicate.ContinuousFollowing(1, -1).IsSupported);
        Assert.False(new GoalPredicate(1, GoalPredicateKind.ZeroPitStops, GoalClassScope.GT3, ClassPosition: 1)
            .IsSupported);
        Assert.False(new GoalPredicate(1, GoalPredicateKind.ClassAnyFastestSector, GoalClassScope.GT3, Sector: 1)
            .IsSupported);
    }

    [Fact]
    public void Class_grid_position_uses_the_separate_grid_fact()
    {
        var met = Single(GoalPredicate.ClassGridPositionAtMost(4), RaceFacts(Facts(grid: 4)));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.ClassGridPositionAtMostMet, met.Reason);

        var missed = Single(GoalPredicate.ClassGridPositionAtMost(3), RaceFacts(Facts(grid: 4)));
        Assert.Equal(GoalEvaluationStatus.NotMet, missed.Status);
        Assert.Equal(GoalEvaluationReason.ClassGridPositionAboveMaximum, missed.Reason);

        var unknown = Single(GoalPredicate.ClassGridPositionAtMost(3), RaceFacts(Facts(grid: null)));
        Assert.Equal(GoalEvaluationStatus.Unknown, unknown.Status);
        Assert.Equal(GoalEvaluationReason.MissingClassGridPosition, unknown.Reason);
        Assert.False(GoalEvaluator.Evaluate([Definition(GoalPredicate.ClassGridPositionAtMost(3))],
            RaceFacts(Facts(grid: null))).HasBlockingUnknown);
    }

    [Fact]
    public void Sector_minima_tie_met_and_incomplete_sector_is_unknown()
    {
        var met = Single(GoalPredicate.ClassFastestSector(2), RaceFacts(Facts()));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.ClassFastestSectorMet, met.Reason);

        var missed = Single(GoalPredicate.ClassFastestSector(1), RaceFacts(Facts()));
        Assert.Equal(GoalEvaluationStatus.NotMet, missed.Status);
        Assert.Equal(GoalEvaluationReason.SectorNotClassFastest, missed.Reason);

        var incomplete = Single(GoalPredicate.ClassFastestSector(3),
            RaceFacts(Facts(sectors: [(1, 10, 9, true), (2, 20, 20, true), (3, 30, 29, false)])));
        Assert.Equal(GoalEvaluationStatus.Unknown, incomplete.Status);
        Assert.Equal(GoalEvaluationReason.MissingSectorFacts, incomplete.Reason);
        Assert.False(GoalEvaluator.Evaluate([Definition(GoalPredicate.ClassFastestSector(3))],
            RaceFacts(Facts(sectors: [(1, 10, 9, true), (2, 20, 20, true), (3, 30, 29, false)])))
            .HasBlockingUnknown);
    }

    [Fact]
    public void Any_sector_goal_uses_or_semantics_and_unknown_only_when_no_met_and_incomplete()
    {
        var met = Single(GoalPredicate.ClassAnyFastestSector(),
            RaceFacts(Facts(sectors: [(1, 10, 9, true), (2, 20, 20, true), (3, 30, 29, false)])));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.ClassAnyFastestSectorMet, met.Reason);

        var missed = Single(GoalPredicate.ClassAnyFastestSector(),
            RaceFacts(Facts(sectors: [(1, 10, 9, true), (2, 21, 20, true), (3, 31, 30, true)])));
        Assert.Equal(GoalEvaluationStatus.NotMet, missed.Status);
        Assert.Equal(GoalEvaluationReason.NoClassFastestSector, missed.Reason);

        var unknown = Single(GoalPredicate.ClassAnyFastestSector(),
            RaceFacts(Facts(sectors: [(1, 10, 9, true), (2, 21, 20, true), (3, 30, 29, false)])));
        Assert.Equal(GoalEvaluationStatus.Unknown, unknown.Status);
    }

    [Fact]
    public void Zero_goals_are_met_only_by_explicit_zero_and_unknown_counts_do_not_block()
    {
        Assert.Equal(GoalEvaluationStatus.Met,
            Single(GoalPredicate.ZeroIncidents(), RaceFacts(Facts(incidents: 0))).Status);
        Assert.Equal(GoalEvaluationStatus.NotMet,
            Single(GoalPredicate.ZeroIncidents(), RaceFacts(Facts(incidents: 1))).Status);
        Assert.Equal(GoalEvaluationReason.IncidentsRecorded,
            Single(GoalPredicate.ZeroIncidents(), RaceFacts(Facts(incidents: 1))).Reason);

        var missing = GoalEvaluator.Evaluate([Definition(GoalPredicate.ZeroReceivedPenalties())],
            RaceFacts(Facts(penalties: null)));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(missing.Goals).Status);
        Assert.False(missing.HasBlockingUnknown);

        Assert.Equal(GoalEvaluationStatus.Met,
            Single(GoalPredicate.ZeroPitStops(), RaceFacts(Facts(pitStops: 0))).Status);
        Assert.Equal(GoalEvaluationStatus.NotMet,
            Single(GoalPredicate.ZeroPitStops(), RaceFacts(Facts(pitStops: 2))).Status);
    }

    [Fact]
    public void Fuel_and_virtual_energy_are_strictly_below_the_configured_fraction()
    {
        var met = Single(GoalPredicate.FinishFuelFractionBelow(0.1),
            RaceFacts(Facts(fuel: 0.099)));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.FinishFuelFractionBelowMaximum, met.Reason);

        var equal = Single(GoalPredicate.FinishFuelFractionBelow(0.1),
            RaceFacts(Facts(fuel: 0.1)));
        Assert.Equal(GoalEvaluationStatus.NotMet, equal.Status);
        Assert.Equal(GoalEvaluationReason.FinishFuelFractionAtOrAboveMaximum, equal.Reason);

        var missing = GoalEvaluator.Evaluate([Definition(GoalPredicate.FinishVirtualEnergyFractionBelow(0.2))],
            RaceFacts(Facts(virtualEnergy: null)));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(missing.Goals).Status);
        Assert.Equal(GoalEvaluationReason.MissingFinishVirtualEnergyFraction,
            Assert.Single(missing.Goals).Reason);
        Assert.False(missing.HasBlockingUnknown);
    }

    [Fact]
    public void Telemetry_goals_remain_unknown_without_a_proof_and_do_not_block()
    {
        var overtakes = GoalEvaluator.Evaluate([Definition(GoalPredicate.OvertakesAtLeast(2))],
            RaceFacts(Facts()));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(overtakes.Goals).Status);
        Assert.Equal(GoalEvaluationReason.MissingTelemetryProof, Assert.Single(overtakes.Goals).Reason);
        Assert.False(overtakes.HasBlockingUnknown);

        var following = GoalEvaluator.Evaluate([Definition(GoalPredicate.ContinuousFollowing(1, 5))],
            RaceFacts(Facts()));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(following.Goals).Status);
        Assert.False(following.HasBlockingUnknown);
    }

    [Fact]
    public void Overtake_goal_uses_the_proven_lower_bound_and_decisive_failure()
    {
        var met = Single(GoalPredicate.OvertakesAtLeast(2),
            RaceFacts(WithTelemetry(Proof(provenOvertakes: 2, overtakesDecisive: true))));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.OvertakesAtLeastMet, met.Reason);

        var below = Single(GoalPredicate.OvertakesAtLeast(3),
            RaceFacts(WithTelemetry(Proof(provenOvertakes: 2, overtakesDecisive: true))));
        Assert.Equal(GoalEvaluationStatus.NotMet, below.Status);
        Assert.Equal(GoalEvaluationReason.OvertakesBelowMinimum, below.Reason);

        var unresolved = Single(GoalPredicate.OvertakesAtLeast(3),
            RaceFacts(WithTelemetry(Proof(provenOvertakes: 2, overtakesDecisive: false))));
        Assert.Equal(GoalEvaluationStatus.Unknown, unresolved.Status);
        Assert.Equal(GoalEvaluationReason.OvertakesNotDecisive, unresolved.Reason);
        Assert.False(GoalEvaluator.Evaluate([Definition(GoalPredicate.OvertakesAtLeast(3))],
            RaceFacts(WithTelemetry(Proof(provenOvertakes: 2, overtakesDecisive: false))))
            .HasBlockingUnknown);
    }

    [Fact]
    public void Following_goal_uses_the_goal_bound_proven_window_and_never_infers_failure()
    {
        var met = Single(GoalPredicate.ContinuousFollowing(1.5, 5),
            RaceFacts(WithTelemetry(Proof(following: [("measurement", 1.5, 10, true)]))));
        Assert.Equal(GoalEvaluationStatus.Met, met.Status);
        Assert.Equal(GoalEvaluationReason.ContinuousFollowingMet, met.Reason);

        var below = Single(GoalPredicate.ContinuousFollowing(1.5, 11),
            RaceFacts(WithTelemetry(Proof(following: [("measurement", 1.5, 10, true)]))));
        Assert.Equal(GoalEvaluationStatus.Unknown, below.Status);
        Assert.Equal(GoalEvaluationReason.ContinuousFollowingNotDecisive, below.Reason);
        Assert.False(GoalEvaluator.Evaluate([Definition(GoalPredicate.ContinuousFollowing(1.5, 11))],
            RaceFacts(WithTelemetry(Proof(following: [("measurement", 1.5, 10, true)]))))
            .HasBlockingUnknown);

        var unresolved = Single(GoalPredicate.ContinuousFollowing(1.5, 11),
            RaceFacts(WithTelemetry(Proof(following: [("measurement", 1.5, 10, false)]))));
        Assert.Equal(GoalEvaluationStatus.Unknown, unresolved.Status);
        Assert.Equal(GoalEvaluationReason.ContinuousFollowingNotDecisive, unresolved.Reason);

        var wrongGap = Single(GoalPredicate.ContinuousFollowing(2.0, 5),
            RaceFacts(WithTelemetry(Proof(following: [("measurement", 1.5, 10, true)]))));
        Assert.Equal(GoalEvaluationStatus.Unknown, wrongGap.Status);
        Assert.Equal(GoalEvaluationReason.MissingFollowingProof, wrongGap.Reason);
    }

    [Fact]
    public void Incomplete_or_structurally_invalid_telemetry_is_unknown()
    {
        var incomplete = Proof() with { Complete = false };
        Assert.Equal(GoalEvaluationStatus.Unknown,
            Single(GoalPredicate.OvertakesAtLeast(1), RaceFacts(WithTelemetry(incomplete))).Status);

        var invalidHash = Proof() with { FramesSha256 = "short" };
        var result = GoalEvaluator.Evaluate([Definition(GoalPredicate.OvertakesAtLeast(1))],
            RaceFacts(WithTelemetry(invalidHash)));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(result.Goals).Status);
        Assert.False(result.HasBlockingUnknown);

        // Telemetry is still being implemented; nulls in persisted proof fields must stay Unknown,
        // not throw out of settlement or reload.
        var nullHash = Proof() with { SummarySha256 = null! };
        Assert.Equal(GoalEvaluationStatus.Unknown,
            Single(GoalPredicate.OvertakesAtLeast(1), RaceFacts(WithTelemetry(nullHash))).Status);

        var nullFollowing = Proof() with { Following = default };
        Assert.Equal(GoalEvaluationStatus.Unknown,
            Single(GoalPredicate.ContinuousFollowing(1.5, 5),
                RaceFacts(WithTelemetry(nullFollowing))).Status);
    }

    [Fact]
    public void Dnf_qualifying_and_base_fact_failures_still_control_measurement_goals()
    {
        var dnf = Single(GoalPredicate.ZeroIncidents(), RaceFacts(Facts(), status: "DNF"));
        Assert.Equal(GoalEvaluationStatus.NotMet, dnf.Status);
        Assert.Equal(GoalEvaluationReason.RaceDidNotFinish, dnf.Reason);

        var qualifying = GoalEvaluator.Evaluate([Definition(GoalPredicate.ZeroIncidents())],
            new GoalEvaluationFacts(SessionKind.Qualifying, "Finished Normally", 1, true, [Evidence],
                GoalFacts: Facts()));
        Assert.Equal(GoalEvaluationStatus.NotMet, Assert.Single(qualifying.Goals).Status);
        Assert.Equal(GoalEvaluationReason.QualifyingDoesNotAwardStars, Assert.Single(qualifying.Goals).Reason);

        var notReady = GoalEvaluator.Evaluate([Definition(GoalPredicate.ZeroIncidents())],
            RaceFacts(Facts(incidents: null), ready: false));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(notReady.Goals).Status);
        Assert.Equal(GoalEvaluationReason.FactsNotReady, Assert.Single(notReady.Goals).Reason);
        Assert.True(notReady.HasBlockingUnknown);
    }

    [Fact]
    public void Invalid_measurement_parameters_block_as_configuration_failures()
    {
        var invalid = new GoalDefinition(Goal, "invalid", 1,
            new GoalPredicate(1, GoalPredicateKind.ClassFastestSector, GoalClassScope.GT3, Sector: 9));
        var result = GoalEvaluator.Evaluate([invalid], RaceFacts(Facts()));

        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(result.Goals).Status);
        Assert.Equal(GoalEvaluationReason.InvalidGoalParameters, Assert.Single(result.Goals).Reason);
        Assert.True(result.HasBlockingUnknown);
    }

    [Fact]
    public void Missing_class_position_stays_blocking_for_the_legacy_kind()
    {
        var result = GoalEvaluator.Evaluate([Definition(GoalPredicate.ClassPositionAtMost(3))],
            RaceFacts(Facts(), classPosition: null));

        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(result.Goals).Status);
        Assert.Equal(GoalEvaluationReason.MissingClassPosition, Assert.Single(result.Goals).Reason);
        Assert.True(result.HasBlockingUnknown);
    }
}
