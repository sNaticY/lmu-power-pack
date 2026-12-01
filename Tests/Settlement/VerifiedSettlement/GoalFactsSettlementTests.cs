using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

public sealed class GoalFactsSettlementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "goal-facts-settlement-tests", Guid.NewGuid().ToString("N"));

    private static readonly StableGoalId Finish = new("goal-finish");
    private static readonly StableGoalId Grid = new("goal-grid");
    private static readonly StableGoalId Incidents = new("goal-incidents");
    private static readonly StableGoalId Overtakes = new("goal-overtakes");
    private static readonly StableGoalId Following = new("goal-following");
    private static readonly StableGoalId Fuel = new("goal-fuel");

    private static EventDefinition Definition => new(
        VerifiedSettlementFixture.Event, "Goal facts event", EventType.Single, LicenseGrade.R, 0, [],
        OwnershipRequirements.None,
        [new StageDefinition(VerifiedSettlementFixture.Stage, "Round",
            [
                new(Finish, "Finish", 1, GoalPredicate.Finished()),
                new(Grid, "Grid", 1, GoalPredicate.ClassGridPositionAtMost(3)),
                new(Incidents, "No incidents", 1, GoalPredicate.ZeroIncidents()),
                new(Overtakes, "Overtakes", 1, GoalPredicate.OvertakesAtLeast(1)),
                new(Fuel, "Fuel", 1, GoalPredicate.FinishFuelFractionBelow(0.1))
            ])
        {
            RaceInfo = new("Monza", "Race", 10)
        }],
        []);

    private static EventDefinition TelemetryDefinition => new(
        VerifiedSettlementFixture.Event, "Telemetry goals event", EventType.Single, LicenseGrade.R, 0, [],
        OwnershipRequirements.None,
        [new StageDefinition(VerifiedSettlementFixture.Stage, "Round",
            [
                new(Finish, "Finish", 1, GoalPredicate.Finished()),
                new(Overtakes, "Overtakes", 1, GoalPredicate.OvertakesAtLeast(1)),
                new(Following, "Following", 1, GoalPredicate.ContinuousFollowing(1.0, 5.0))
            ])
        {
            RaceInfo = new("Monza", "Race", 10)
        }],
        []);

    private sealed class TelemetryProofReader(Func<TelemetryGoalProofRequest, TelemetryGoalProof?> factory)
        : ITelemetryGoalProofReader
    {
        internal TelemetryGoalProofRequest? Request { get; private set; }
        internal TelemetryGoalProof? Proof { get; private set; }

        public Task<TelemetryGoalProof?> ReadAsync(TelemetryGoalProofRequest request,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            Proof = factory(request);
            return Task.FromResult(Proof);
        }
    }

    private static TelemetryGoalProof ProofFor(TelemetryGoalProofRequest request, int provenOvertakes = 1) =>
        new(TelemetryGoalProof.CurrentVersion, request.Binding, request.ExecutionFingerprint,
            "recording-id", new string('A', 64), 100, new string('B', 64), 200, true,
            provenOvertakes, true,
            request.FollowingGoals.OrderBy(goal => goal.GoalId, StringComparer.Ordinal)
                .Select(goal => new TelemetryGoalFollowing(goal.GoalId, goal.MaximumGapSeconds, 10, true))
                .ToImmutableArray());

    [Fact]
    public async Task V2_receipt_persists_unknown_measurements_without_blocking_safety_or_known_goals()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root, definition: Definition);
        Assert.Equal(OfficialQualifyingEndStatus.Applied, (await fixture.RecordQualifyingEndAsync()).Status);
        Assert.Equal(OfficialSettlementStatus.Applied, (await fixture.SettleQualifyingAsync()).Status);
        Assert.Equal(OfficialFinalityStatus.Applied, (await fixture.AssessRaceFinalityAsync()).Status);

        var race = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Contains(Finish, race.GoalsMet);
        Assert.Contains(Incidents, race.GoalsMet);
        Assert.DoesNotContain(Grid, race.GoalsMet);
        Assert.DoesNotContain(Overtakes, race.GoalsMet);
        Assert.DoesNotContain(Fuel, race.GoalsMet);

        var snapshot = await fixture.LoadAsync();
        var receipt = snapshot.Verified!.Receipts.Single(entry => entry.Kind == SessionKind.Race);
        Assert.Equal(OfficialVerifiedVersions.ReceiptV2, receipt.Version);
        Assert.NotNull(receipt.GoalFacts);
        Assert.Equal(0, receipt.GoalFacts!.IncidentCount);
        Assert.Equal(0, receipt.GoalFacts.ReceivedPenaltyCount);
        Assert.All(receipt.GoalFacts.Sectors, sector => Assert.False(sector.Complete));
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Grid
            && goal.Status == "Unknown" && goal.Reason == "MissingClassGridPosition");
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Overtakes
            && goal.Status == "Unknown" && goal.Reason == "MissingTelemetryProof");
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Fuel
            && goal.Status == "Unknown" && goal.Reason == "MissingFinishFuelFraction");
        Assert.Equal(2, snapshot.SafetyLedger.Length);

        // The exact v2 receipt reloads through the store's full replay validation.
        var reloaded = (await new OfficialCareerStore(fixture.Root)
            .LoadAsync(VerifiedSettlementFixture.Career))!;
        var persisted = reloaded.Verified!.Receipts.Single(entry => entry.Kind == SessionKind.Race);
        Assert.Equal(receipt.RequestFingerprint, persisted.RequestFingerprint);
        Assert.Equal(receipt.FactsDigest, persisted.FactsDigest);
        Assert.Equal(receipt.GoalFacts.Version, persisted.GoalFacts!.Version);

        var replay = await new OfficialSettlementService(new OfficialCareerStore(fixture.Root),
            new LmuEvidenceStore(fixture.Root), () => VerifiedSettlementFixture.Now.AddMinutes(30))
            .SettleAsync(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.RaceSession,
                race.RequestId, 999);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        Assert.Equal(race.GoalsMet.ToArray(), replay.GoalsMet.ToArray());
    }

    [Fact]
    public async Task Resumed_race_keeps_full_history_measurements_unknown_and_reloads()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root, definition: Definition);
        await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, (await fixture.SettleQualifyingAsync()).Status);
        var (_, finality) = await fixture.CreateResumeBranchAsync();
        Assert.NotNull(finality);

        var race = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Contains(Finish, race.GoalsMet);
        Assert.DoesNotContain(Incidents, race.GoalsMet);
        Assert.DoesNotContain(Overtakes, race.GoalsMet);
        Assert.DoesNotContain(Fuel, race.GoalsMet);

        var receipt = (await fixture.LoadAsync()).Verified!.Receipts
            .Single(entry => entry.Kind == SessionKind.Race);
        Assert.Equal(OfficialVerifiedVersions.ReceiptV2, receipt.Version);
        Assert.NotNull(receipt.GoalFacts);
        Assert.Null(receipt.GoalFacts!.IncidentCount);
        Assert.Null(receipt.GoalFacts.ReceivedPenaltyCount);
        Assert.All(receipt.GoalFacts.Sectors, sector => Assert.False(sector.Complete));
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Incidents
            && goal.Status == "Unknown" && goal.Reason == "MissingIncidentCount");

        _ = await new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career);
    }

    [Fact]
    public async Task Bound_telemetry_proof_awards_overtake_and_following_and_reloads()
    {
        var reader = new TelemetryProofReader(request => ProofFor(request));
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            definition: TelemetryDefinition, nativeSessionId: 43);
        var settlement = new OfficialSettlementService(fixture.Store, fixture.Evidence,
            () => VerifiedSettlementFixture.Now.AddMinutes(10), reader);
        Assert.Equal(OfficialQualifyingEndStatus.Applied, (await fixture.RecordQualifyingEndAsync()).Status);
        Assert.Equal(OfficialSettlementStatus.Applied, (await settlement.SettleAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), (await fixture.LoadAsync()).Revision)).Status);
        Assert.Equal(OfficialFinalityStatus.Applied, (await fixture.AssessRaceFinalityAsync()).Status);

        var race = await settlement.SettleAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.RaceSession, Guid.NewGuid(),
            (await fixture.LoadAsync()).Revision);
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Contains(Finish, race.GoalsMet);
        Assert.Contains(Overtakes, race.GoalsMet);
        Assert.Contains(Following, race.GoalsMet);

        var request = Assert.IsType<TelemetryGoalProofRequest>(reader.Request);
        Assert.Equal(fixture.Binding.CareerId.Value, request.Binding.CareerId);
        Assert.Equal(fixture.Binding.EventId.Value, request.Binding.EventId);
        Assert.Equal(fixture.Binding.AttemptId.Value, request.Binding.AttemptId);
        Assert.Equal(fixture.Binding.StageId.Value, request.Binding.StageId);
        Assert.Equal(fixture.RaceSession.Value, request.Binding.SessionId);
        Assert.Equal(SessionKind.Race, request.Binding.Kind);
        Assert.Equal(43, request.Binding.NativeSessionId);
        Assert.Equal(fixture.Binding.ContentSha256, request.Binding.ContentSha256);
        Assert.Equal("Player", request.ExpectedIdentity.PlayerName);
        Assert.Equal("car-1.VEH", request.ExpectedIdentity.VehicleFile);
        Assert.Equal("car-1", request.ExpectedIdentity.CarAssetId);
        var following = Assert.Single(request.FollowingGoals);
        Assert.Equal(Following.Value, following.GoalId);
        Assert.Equal(1.0, following.MaximumGapSeconds);
        Assert.Equal(5.0, following.MinimumDurationSeconds);

        var settled = await fixture.LoadAsync();
        var receipt = settled.Verified!.Receipts
            .Single(entry => entry.Kind == SessionKind.Race);
        Assert.NotNull(receipt.GoalFacts!.Telemetry);
        Assert.Equal(1, receipt.GoalFacts.Telemetry.ProvenOvertakes);
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Overtakes && goal.Status == "Met");
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Following && goal.Status == "Met");

        // Persistence compares the proof against the archived binding/execution, not only the
        // receipt's echoed identity fields.
        var audit = Assert.Single(settled.Verified.CompletedAttempts);
        Assert.True(OfficialCareerStore.TelemetryMatchesContext(receipt, receipt.GoalFacts.Telemetry,
            audit.OriginalBinding, audit.OriginalExecution));
        var wrongRun = receipt.GoalFacts.Telemetry with
        {
            Binding = receipt.GoalFacts.Telemetry.Binding with { RunId = "other-run" }
        };
        Assert.False(OfficialCareerStore.TelemetryMatchesContext(receipt, wrongRun,
            audit.OriginalBinding, audit.OriginalExecution));
        var wrongExecution = receipt.GoalFacts.Telemetry with { ExecutionFingerprint = "other" };
        Assert.False(OfficialCareerStore.TelemetryMatchesContext(receipt, wrongExecution,
            audit.OriginalBinding, audit.OriginalExecution));

        // The v2 receipt with its typed telemetry proof reloads through the full replay validation.
        var reloaded = (await new OfficialCareerStore(fixture.Root)
            .LoadAsync(VerifiedSettlementFixture.Career))!;
        var persisted = reloaded.Verified!.Receipts.Single(entry => entry.Kind == SessionKind.Race);
        Assert.Equal(receipt.RequestFingerprint, persisted.RequestFingerprint);
        Assert.NotNull(persisted.GoalFacts!.Telemetry);
    }

    [Fact]
    public async Task Wrong_binding_telemetry_proof_leaves_telemetry_goals_unknown_without_blocking()
    {
        var reader = new TelemetryProofReader(request => ProofFor(request)
            with { Binding = request.Binding with { CareerId = "other-career" } });
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            definition: TelemetryDefinition, nativeSessionId: 44);
        var settlement = new OfficialSettlementService(fixture.Store, fixture.Evidence,
            () => VerifiedSettlementFixture.Now.AddMinutes(10), reader);
        await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, (await settlement.SettleAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), (await fixture.LoadAsync()).Revision)).Status);
        await fixture.AssessRaceFinalityAsync();

        var race = await settlement.SettleAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.RaceSession, Guid.NewGuid(),
            (await fixture.LoadAsync()).Revision);
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Contains(Finish, race.GoalsMet);
        Assert.DoesNotContain(Overtakes, race.GoalsMet);
        Assert.DoesNotContain(Following, race.GoalsMet);

        var receipt = (await fixture.LoadAsync()).Verified!.Receipts
            .Single(entry => entry.Kind == SessionKind.Race);
        Assert.Null(receipt.GoalFacts!.Telemetry);
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Overtakes
            && goal.Status == "Unknown" && goal.Reason == "MissingTelemetryProof");
        Assert.Contains(receipt.Goals, goal => goal.GoalId == Following
            && goal.Status == "Unknown" && goal.Reason == "MissingTelemetryProof");

        _ = await new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
