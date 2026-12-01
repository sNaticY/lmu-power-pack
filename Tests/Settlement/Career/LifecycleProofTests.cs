using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Lifecycle;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Career;

public sealed class LifecycleProofTests
{
    private static readonly SessionId Qualifying = new("q-session");
    private static readonly SessionId Race = new("r-session");
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly QToRaceLifecycleContext Context = new(
        new CareerId("context-career"), new AttemptId("context-attempt"), Qualifying, Race,
        "run-1", new string('A', 64), Start.AddMinutes(-1));

    [Fact]
    public void Explicit_ordered_Q_then_R_observation_is_a_positive_proof()
    {
        var proof = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start),
                Observation(LmuSessionPhase.Race, "RACE1", Start.AddMinutes(5))],
            Context);

        Assert.Equal(QToRaceLifecycleState.Observed, proof.State);
        Assert.Equal(Qualifying, proof.QualifyingSession);
        Assert.Equal(Race, proof.RaceSession);
        Assert.Equal("RACE1", proof.RaceObservation!.SessionToken);
        Assert.Equal(Start.AddMinutes(5), proof.ObservedAtUtc);
        Assert.Equal("fake-lifecycle", proof.Source);
        Assert.False(string.IsNullOrWhiteSpace(proof.RawDigest));
        Assert.Equal("run-1", proof.Context!.ExecutionRunId);
    }

    [Fact]
    public void Observations_predating_dispatch_or_mismatched_context_fail_closed()
    {
        var stale = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start.AddMinutes(-2)),
                Observation(LmuSessionPhase.Race, "RACE1", Start.AddMinutes(5))],
            Context);
        Assert.Equal(QToRaceLifecycleState.Unknown, stale.State);
        Assert.Contains("predates", stale.Reason, StringComparison.OrdinalIgnoreCase);

        var noContext = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start),
                Observation(LmuSessionPhase.Race, "RACE1", Start.AddMinutes(5))],
            Qualifying, Race);
        Assert.Equal(QToRaceLifecycleState.Unknown, noContext.State);
        Assert.Null(noContext.Context);
    }

    [Fact]
    public void Missing_race_or_unknown_phase_fails_closed_as_unknown()
    {
        var missing = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start)], Context);
        Assert.Equal(QToRaceLifecycleState.Unknown, missing.State);
        Assert.Contains("Both explicit", missing.Reason, StringComparison.Ordinal);

        var unknown = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start),
                new LmuSessionLifecycleObservation(LmuSessionPhase.Unknown, null,
                    Start.AddMinutes(1), "fake-lifecycle", string.Empty, "unreadable"),
                Observation(LmuSessionPhase.Race, "RACE1", Start.AddMinutes(5))],
            Context);
        Assert.Equal(QToRaceLifecycleState.Unknown, unknown.State);
        Assert.Contains("unknown", unknown.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wrong_order_or_same_token_is_not_positive()
    {
        var wrongOrder = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "QUALIFY1", Start.AddMinutes(5)),
                Observation(LmuSessionPhase.Race, "RACE1", Start)],
            Context);
        Assert.Equal(QToRaceLifecycleState.Unknown, wrongOrder.State);

        var sameToken = QToRaceLifecycleEvaluator.Evaluate(
            [Observation(LmuSessionPhase.Qualifying, "SAME", Start),
                Observation(LmuSessionPhase.Race, "SAME", Start.AddMinutes(5))],
            Context);
        Assert.Equal(QToRaceLifecycleState.Unknown, sameToken.State);
    }

    [Fact]
    public async Task Unsupported_source_returns_unknown_with_a_clear_reason()
    {
        var source = new UnsupportedQToRaceTransitionSource();

        var proof = await source.CaptureAsync(Qualifying, Race, CancellationToken.None);

        Assert.Equal(QToRaceLifecycleState.Unknown, proof.State);
        Assert.Contains("No reliable explicit LMU session discriminator", proof.Reason, StringComparison.Ordinal);
        Assert.Contains("Q collected is not", proof.Reason, StringComparison.Ordinal);
    }

    private static LmuSessionLifecycleObservation Observation(
        LmuSessionPhase phase, string token, DateTimeOffset at) =>
        new(phase, token, at, "fake-lifecycle", LmuLifecycleDigest.Of(phase + token));
}
