using System.Collections.Immutable;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

public sealed class VerifiedSettlementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "verified-settlement-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Changed_and_removed_goals_keep_the_original_awards_and_safety_score()
    {
        var original = VerifiedSettlementFixture.Definition;
        var goal = original.Stages[0].Goals.Single(g => g.Id == VerifiedSettlementFixture.PodiumGoal);
        var oldGoal = goal with { Stars = 3, Predicate = GoalPredicate.ClassPositionAtMost(5) };
        var oldEvent = original with { Stages = [original.Stages[0] with { Goals = [oldGoal] }] };
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml(classPosition: 4), definition: oldEvent);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        var settled = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, settled.Status);
        var before = await fixture.LoadAsync();
        Assert.Equal(3, Assert.Single(before.StarAwards!.Value).Stars);

        var newGoal = oldGoal with { Stars = 5, Predicate = GoalPredicate.ClassPositionAtMost(3) };
        var newEvent = original with { Stages = [original.Stages[0] with { Goals = [newGoal] }] };
        foreach (var snapshot in new[] { before, before with { StarAwards = null } })
        {
            var current = new OfficialCareerProgress(snapshot, new ContentCatalog([newEvent]));
            Assert.False(current.IsComplete(newEvent.Id, newGoal));
            Assert.True(current.IsComplete(oldEvent.Id, oldGoal));
            Assert.Equal(3, current.EarnedStars);
            Assert.Equal(3, new OfficialCareerProgress(snapshot, new ContentCatalog([])).EarnedStars);
            var frozen = FrozenOfficialEvent.Capture(newEvent, VerifiedSettlementFixture.RulesVersion);
            Assert.Equal(3, Assert.Single(OfficialStarAwards.Append(snapshot, frozen, [newGoal.Id])).Stars);
        }

        Assert.Equal(OfficialSettlementStatus.Replayed, (await fixture.SettleRaceAsync(settled.RequestId)).Status);
        var reloaded = await new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career);
        Assert.Equal(before.Safety.GradeScore, reloaded!.Safety.GradeScore);
        Assert.Equal(before.SafetyLedger.Length, reloaded.SafetyLedger.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Qualifying_safety_uses_frozen_private_mode_and_survives_reload_and_replay(bool privateQualifying)
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root, privateQualifying: privateQualifying);
        await fixture.RecordQualifyingEndAsync();
        var before = await fixture.LoadAsync();
        var settled = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, settled.Status);
        var after = (await new OfficialCareerStore(_root).LoadAsync(VerifiedSettlementFixture.Career))!;
        var entry = Assert.Single(after.SafetyLedger).Settlement;
        var open = Assert.IsType<SafetySettlementResult.Settled>(SafetyEngine.Settle(before.Safety,
            new SessionSafetyFacts { SessionId = fixture.QualifyingSession, Kind = SessionKind.Qualifying,
                Records = after.Verified!.Receipts.Single().SafetyRecords, HasFinalDnf = false,
                Source = FactSource.VerifiedLmu }, ImmutableDictionary<SessionId, SettledSession>.Empty));
        Assert.Equal(open.Diagnostics.FinalChange * (privateQualifying ? 0.2m : 1m), entry.Diagnostics.FinalChange);
        Assert.Equal(privateQualifying, entry.Fingerprint.IsPrivateQualifying);
        var replay = await fixture.SettleQualifyingAsync(settled.RequestId);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        Assert.Equal(after.Safety.GradeScore, (await fixture.LoadAsync()).Safety.GradeScore);
    }

    [Theory]
    [InlineData("55.0000", 50)]
    [InlineData("48.1230", 48.123)]
    [InlineData("--.----", 50)]
    public async Task Best_laps_use_verified_archives_keep_fastest_and_survive_reload(string raceTime, double expected)
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml().Replace("50.0000", raceTime));
        await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, (await fixture.SettleQualifyingAsync()).Status);
        var first = Assert.Single((await fixture.LoadAsync()).Verified!.BestLaps!.Value);
        Assert.Equal(TimeSpan.FromSeconds(50), first.LapTime);
        Assert.Equal(fixture.QualifyingSession, first.SessionId);

        await fixture.AssessRaceFinalityAsync();
        var settled = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, settled.Status);
        var reloaded = await new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career);
        var best = Assert.Single(reloaded!.Verified!.BestLaps!.Value);
        Assert.Equal(TimeSpan.FromSeconds(expected), best.LapTime);
        Assert.Equal(expected < 50 ? fixture.RaceSession : fixture.QualifyingSession, best.SessionId);
        Assert.Equal("Test Venue", best.TrackName);
        Assert.Equal("Car", best.CarName);
        var before = await fixture.SnapshotBytesAsync();
        Assert.Equal(OfficialSettlementStatus.Replayed, (await fixture.SettleRaceAsync(settled.RequestId)).Status);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Qualifying_then_normal_race_is_terminal_audited_reloaded_replayable_and_allows_new_attempt()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var end = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, end.Status);

        var q = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, q.Status);
        Assert.Equal(ResultState.None, q.Result);
        Assert.Empty(q.GoalsMet);
        var afterQ = await fixture.LoadAsync();
        var qReceipt = Assert.Single(afterQ.Verified!.Receipts);
        Assert.Equal(SessionKind.Qualifying, qReceipt.Kind);
        Assert.Equal(FactSource.VerifiedLmu, qReceipt.Source);
        Assert.Single(afterQ.Verified.QualifyingEnds);
        Assert.Single(afterQ.SafetyLedger);
        Assert.NotNull(afterQ.ActiveBinding);
        Assert.NotNull(afterQ.ActiveExecution);
        Assert.Null(afterQ.Finality);
        Assert.Empty(afterQ.Verified.CompletedAttempts);

        var finality = await fixture.AssessRaceFinalityAsync();
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
        Assert.True(finality.SafetyFactsReady);

        var race = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Equal(ResultState.Finished, race.Result);
        Assert.Equal(3, race.GoalsMet.Length);

        var after = await fixture.LoadAsync();
        Assert.Equal(2, after.SafetyLedger.Length);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.ActiveExecution);
        Assert.Null(after.Finality);
        var raceReceipt = after.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        Assert.Equal(qReceipt.RequestFingerprint, raceReceipt.QualifyingReceiptId);
        Assert.Equal(OfficialVerifiedFinalityProofKind.NormalFinality, raceReceipt.FinalityProof!.Kind);
        var audit = Assert.Single(after.Verified.CompletedAttempts);
        Assert.Equal(ResultState.Finished, audit.Outcome);
        Assert.Equal(raceReceipt.RequestFingerprint, audit.TerminalReceiptFingerprint);
        Assert.Equal(fixture.Binding.AttemptId, audit.OriginalBinding.AttemptId);
        Assert.NotNull(audit.OriginalExecution.Eligibility);
        Assert.Equal(raceReceipt.FinalityProof.ProofId, Assert.Single(audit.OriginalFinality.Finalities).FinalityId);

        // Re-read after terminal clears: no rewrite and no load-time promotion.
        var bytes = await fixture.SnapshotBytesAsync();
        _ = await new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career);
        Assert.Equal(bytes, await fixture.SnapshotBytesAsync());

        // Exact replay happens before revision/binding/archive checks, even with a stale revision.
        var replay = await new OfficialSettlementService(new OfficialCareerStore(fixture.Root),
            new LmuEvidenceStore(fixture.Root), () => VerifiedSettlementFixture.Now.AddMinutes(30))
            .SettleAsync(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.RaceSession,
                race.RequestId, 999);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        Assert.Equal(bytes, await fixture.SnapshotBytesAsync());

        var next = await new OfficialEntryService(new OfficialCareerStore(fixture.Root),
            new ContentCatalog([VerifiedSettlementFixture.Definition]), () => VerifiedSettlementFixture.Now.AddHours(1))
            .BeginAsync(VerifiedSettlementFixture.Career, VerifiedSettlementFixture.Event,
                [SessionKind.Qualifying, SessionKind.Race], VerifiedSettlementFixture.RulesVersion, after.Revision);
        Assert.IsType<OfficialEntryResult.Bound>(next);
    }

    [Fact]
    public async Task Race_before_qualifying_and_qualifying_without_lifecycle_end_are_blocked_without_write()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var before = await fixture.SnapshotBytesAsync();
        var noEnd = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, noEnd.Status);
        Assert.Contains("qualifying-end", noEnd.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());

        var end = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, end.Status);
        await fixture.SettleQualifyingAsync();
        var afterQ = await fixture.LoadAsync();
        var raceBeforeFinality = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, raceBeforeFinality.Status);
        Assert.Contains("finality", raceBeforeFinality.Reason, StringComparison.OrdinalIgnoreCase);
        var after = await fixture.LoadAsync();
        Assert.Equal(afterQ.Revision, after.Revision);
        Assert.Single(after.Verified!.Receipts);
        Assert.NotNull(after.ActiveBinding);
    }

    [Fact]
    public async Task Dnf_requires_human_decision_and_extra_4x_is_applied_once()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml("DNF", 4));
        await fixture.RecordQualifyingEndAsync();
        var q = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, q.Status);

        var missingDecision = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, missingDecision.Status);
        Assert.Contains("FinalDnf", missingDecision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Single((await fixture.LoadAsync()).SafetyLedger);

        var decision = await fixture.DecideFinalDnfAsync(SessionKind.Race);
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var race = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, race.Status);
        Assert.Equal(ResultState.Dnf, race.Result);
        Assert.Empty(race.GoalsMet);

        var after = await fixture.LoadAsync();
        var settled = after.SafetyLedger.Single(e => e.SessionId == fixture.RaceSession).Settlement;
        Assert.Equal(4, settled.Diagnostics.DnfExtraX);
        Assert.Equal(ResultState.Dnf, after.Career.Stages[VerifiedSettlementFixture.Stage].Result);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.Finality);
        var receipt = after.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        Assert.Equal(OfficialVerifiedFinalityProofKind.FinalDnf, receipt.FinalityProof!.Kind);
        var audit = Assert.Single(after.Verified.CompletedAttempts);
        Assert.Equal(ResultState.Dnf, audit.Outcome);

        var bytes = await fixture.SnapshotBytesAsync();
        var replay = await fixture.SettleRaceAsync(race.RequestId);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        Assert.Single((await fixture.LoadAsync()).SafetyLedger.Where(e => e.SessionId == fixture.RaceSession));
        Assert.Equal(bytes, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Missing_verified_facts_block_without_partial_mutation_or_clear()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.Document("Race", 10, classPosition: 1, carClass: null));
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var finality = await fixture.AssessRaceFinalityAsync();
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
        var before = await fixture.SnapshotBytesAsync();

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
        var snapshot = await fixture.LoadAsync();
        Assert.Single(snapshot.Verified!.Receipts);
        Assert.NotNull(snapshot.ActiveBinding);
        Assert.NotNull(snapshot.ActiveExecution);
        Assert.NotNull(snapshot.Finality);
    }

    [Fact]
    public async Task Concurrent_same_request_is_one_receipt_and_duplicate_or_stale_intent_is_rejected()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        var requestId = Guid.NewGuid();
        var other = new OfficialSettlementService(new OfficialCareerStore(fixture.Root),
            new LmuEvidenceStore(fixture.Root), () => VerifiedSettlementFixture.Now.AddMinutes(10));
        var results = await Task.WhenAll(
            fixture.SettleQualifyingAsync(requestId),
            other.SettleAsync(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId,
                fixture.QualifyingSession, requestId,
                (await fixture.LoadAsync()).Revision));

        Assert.Contains(results, r => r.Status == OfficialSettlementStatus.Applied);
        Assert.All(results, r => Assert.True(r.Status is OfficialSettlementStatus.Applied
            or OfficialSettlementStatus.Replayed));
        var after = await fixture.LoadAsync();
        Assert.Single(after.Verified!.Receipts);
        Assert.Single(after.SafetyLedger);

        var otherRequest = await fixture.SettleQualifyingAsync(Guid.NewGuid());
        Assert.Equal(OfficialSettlementStatus.Blocked, otherRequest.Status);
        var conflict = await fixture.Settlement.SettleAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.RaceSession, requestId, after.Revision);
        Assert.Equal(OfficialSettlementStatus.Blocked, conflict.Status);
        Assert.Contains("different settlement intent", conflict.Reason, StringComparison.OrdinalIgnoreCase);

        var stale = await fixture.Settlement.SettleAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.RaceSession, Guid.NewGuid(), after.Revision - 1);
        Assert.Equal(OfficialSettlementStatus.Blocked, stale.Status);
        Assert.Contains("reload", stale.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tampered_archive_blocks_new_race_award_even_after_qualifying_receipt()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        var snapshot = await fixture.LoadAsync();
        var qArchive = snapshot.Reviews.Single(r => r.Context.SessionId == fixture.QualifyingSession)
            .Evidence.Archive.ArchivedPath;
        await File.AppendAllTextAsync(qArchive, "<!-- tampered after qualifying settlement -->");
        var before = await fixture.SnapshotBytesAsync();

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("qualifying evidence", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
        Assert.NotNull((await fixture.LoadAsync()).ActiveBinding);
    }

    [Fact]
    public async Task Verified_envelope_schema_and_receipt_tampering_are_corrupt_without_rewrite()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var original = await File.ReadAllTextAsync(fixture.SnapshotPath);

        async Task AssertCorrupt(Action<JsonNode> mutate)
        {
            var node = JsonNode.Parse(original)!;
            mutate(node);
            await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
            var edited = await fixture.SnapshotBytesAsync();
            var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
            Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
            Assert.Equal(edited, await fixture.SnapshotBytesAsync());
        }

        await AssertCorrupt(node => node["schemaVersion"] = 1);
        await AssertCorrupt(node => node["syntheticFixture"] = true);
        await AssertCorrupt(node => node["verified"]!["receipts"]![0]!["source"] = "SyntheticFixture");
        await AssertCorrupt(node => node["verified"]!["receipts"]![0]!["factsDigest"] = new string('0', 64));
        await AssertCorrupt(node => node["verified"]!["qualifyingEnds"]![0]!["evidenceSha256"] = new string('0', 64));
    }

    [Fact]
    public async Task Completed_attempt_audit_tampering_is_corrupt_and_schema_stays_two()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        await fixture.SettleRaceAsync();
        var json = await File.ReadAllTextAsync(fixture.SnapshotPath);
        using (var document = System.Text.Json.JsonDocument.Parse(json))
            Assert.Equal(2, document.RootElement.GetProperty("schemaVersion").GetInt32());

        var node = JsonNode.Parse(json)!;
        node["verified"]!["completedAttempts"]![0]!["outcome"] = "Dnf";
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Qualifying_terminal_dnf_creates_no_race_receipt_and_clears_active_state()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml("DNF", 2)
                : VerifiedSettlementFixture.RaceXml());
        var decision = await fixture.DecideFinalDnfAsync(SessionKind.Qualifying);
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var result = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, result.Status);
        Assert.Equal(ResultState.Dnf, result.Result);

        var after = await fixture.LoadAsync();
        var receipt = Assert.Single(after.Verified!.Receipts);
        Assert.Equal(SessionKind.Qualifying, receipt.Kind);
        Assert.DoesNotContain(after.Verified.Receipts, r => r.Kind == SessionKind.Race);
        Assert.Single(after.Verified.CompletedAttempts);
        Assert.Equal(ResultState.Dnf, after.Verified.CompletedAttempts[0].Outcome);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.ActiveExecution);
        Assert.Null(after.Finality);
        Assert.Equal(4, Assert.Single(after.SafetyLedger).Settlement.Diagnostics.DnfExtraX);
        Assert.Equal(ResultState.Dnf, after.Career.Stages[VerifiedSettlementFixture.Stage].Result);

        var replay = await fixture.SettleQualifyingAsync(result.RequestId);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Atomic_terminal_commit_failure_never_leaves_partial_state(bool afterPromotion)
    {
        var store = new HookedStore(Path.Combine(_root, "store"));
        using var fixture = await VerifiedSettlementFixture.CreateAsync(
            Path.Combine(_root, "harness"), storeFactory: _ => store,
            xmlFor: kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml());
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        var before = await fixture.LoadAsync();
        var beforeBytes = await fixture.SnapshotBytesAsync();

        store.Fail = true;
        store.AfterPromotion = afterPromotion;
        var requestId = Guid.NewGuid();
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => fixture.SettleRaceAsync(requestId));
        store.Fail = false;

        var loaded = await fixture.Store.LoadAsync(VerifiedSettlementFixture.Career);
        Assert.NotNull(loaded);
        if (afterPromotion)
        {
            Assert.Single(loaded.Verified!.CompletedAttempts);
            Assert.Null(loaded.ActiveBinding);
            var replay = await fixture.SettleRaceAsync(requestId);
            Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        }
        else
        {
            Assert.Equal(before.Revision, loaded.Revision);
            Assert.Single(loaded.Verified!.Receipts);
            Assert.NotNull(loaded.ActiveBinding);
            Assert.Equal(beforeBytes, await fixture.SnapshotBytesAsync());
            var retry = await fixture.SettleRaceAsync(requestId);
            Assert.Equal(OfficialSettlementStatus.Applied, retry.Status);
            Assert.Single((await fixture.LoadAsync()).Verified!.CompletedAttempts);
        }
    }

    [Fact]
    public async Task Legacy_content_without_versioned_predicates_cannot_record_qualifying_end()
    {
        var legacy = new EventDefinition(VerifiedSettlementFixture.Event, "Legacy Event", EventType.Single,
            LicenseGrade.R, 0, [], OwnershipRequirements.None,
            [new StageDefinition(VerifiedSettlementFixture.Stage, "Round",
                [
                    new(VerifiedSettlementFixture.FinishGoal, "Finish"),
                    new(VerifiedSettlementFixture.PodiumGoal, "Podium")
                ])
            {
                RaceInfo = new("Monza", "Race", 10)
            }], []);
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root, definition: legacy);
        var before = await fixture.SnapshotBytesAsync();
        var result = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Blocked, result.Status);
        Assert.Contains("newly frozen", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Stored_finality_evidence_mismatch_blocks_race_without_write()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        var snapshot = await fixture.LoadAsync();
        var originalFinality = snapshot.Finality!.Finalities[0];
        var tampered = originalFinality with { EvidenceSha256 = new string('0', 64) };
        tampered = tampered with { FinalityId = OfficialFinalityFingerprints.Finality(tampered) };
        var json = await File.ReadAllTextAsync(fixture.SnapshotPath);
        var node = JsonNode.Parse(json)!;
        node["finality"]!["finalities"]![0]!["evidenceSha256"] = tampered.EvidenceSha256;
        node["finality"]!["finalities"]![0]!["finalityId"] = tampered.FinalityId;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        Assert.NotNull((await fixture.LoadAsync()).Finality);

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("finality", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
        Assert.NotNull((await fixture.LoadAsync()).ActiveBinding);
    }

    [Fact]
    public async Task Incomplete_predicate_mapping_blocks_before_any_settlement_write()
    {
        var partial = new EventDefinition(VerifiedSettlementFixture.Event, "Partial Predicates",
            EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
            [new StageDefinition(VerifiedSettlementFixture.Stage, "Round",
                [
                    new(VerifiedSettlementFixture.FinishGoal, "Finish", 1, GoalPredicate.Finished()),
                    new(VerifiedSettlementFixture.PodiumGoal, "Podium"),
                    new(VerifiedSettlementFixture.WinGoal, "Win", 1, GoalPredicate.ClassPositionAtMost(1))
                ])
            {
                RaceInfo = new("Monza", "Race", 10)
            }], []);
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root, definition: partial);
        var end = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, end.Status);
        var before = await fixture.SnapshotBytesAsync();
        var result = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("predicate", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Resume_branch_settles_from_merged_evidence_and_retains_the_audit()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();

        await fixture.WriteSaveAsync("mid-race.json");
        var snapshot = await fixture.LoadAsync();
        var refresh = await fixture.Finality.RefreshSavesAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, Guid.NewGuid(), snapshot.Revision);
        var race = refresh.Sessions.Single(s => s.Kind == SessionKind.Race);
        Assert.True(race.CanSaveProgress, race.Reason);
        var pause = await fixture.Finality.DecideSaveAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, race.SessionId, Guid.NewGuid(), refresh.Revision,
            refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause before resume");
        Assert.Equal(OfficialFinalityStatus.Applied, pause.Status);
        var observation = await fixture.Finality.BeginResumeObservationAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, race.SessionId,
            Guid.NewGuid(), pause.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, observation.Status);

        await fixture.WriteResultAsync("resume-finish.xml", VerifiedSettlementFixture.RaceXml(laps: 2));
        var capture = await fixture.Finality.CaptureResumeEvidenceAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, race.SessionId,
            Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);
        Assert.True(capture.SafetyFactsReady, capture.Reason);
        Assert.Equal(2, capture.EvidenceCount);

        var finality = await fixture.Finality.AssessNormalFinalityAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, race.SessionId,
            Guid.NewGuid(), capture.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
        Assert.True(finality.FromResumeBranch);

        var branch = Assert.Single((await fixture.LoadAsync()).Finality!.Branches);
        // Restart through fresh service/store instances: the branch must reconstruct from persisted
        // evidence, not a process-local cache.
        var restarted = new OfficialSettlementService(new OfficialCareerStore(fixture.Root),
            new LmuEvidenceStore(fixture.Root), () => VerifiedSettlementFixture.Now.AddMinutes(20));
        var current = await fixture.LoadAsync();
        var result = await restarted.SettleAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.RaceSession, Guid.NewGuid(), current.Revision);
        Assert.True(result.Status == OfficialSettlementStatus.Applied, result.Reason);
        Assert.Equal(ResultState.Finished, result.Result);
        Assert.Equal(3, result.GoalsMet.Length);

        var after = await fixture.LoadAsync();
        var receipt = after.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        Assert.Equal(2, receipt.Evidence.Length);
        Assert.Equal(branch.BranchId, receipt.FinalityProof!.BranchId);
        Assert.Equal(branch.DerivationDigest, receipt.FinalityProof.DerivationDigest);
        Assert.Equal(branch.LeafSha256, receipt.Evidence[^1].Sha256);
        var audit = Assert.Single(after.Verified.CompletedAttempts);
        Assert.Equal(branch.BranchId, Assert.Single(audit.OriginalFinality.Branches).BranchId);
        Assert.Null(after.ActiveBinding);
    }

    [Fact]
    public async Task Tampered_resume_terminal_archive_blocks_settlement_without_leaf_only_success()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.WriteSaveAsync("mid-race.json");
        var snapshot = await fixture.LoadAsync();
        var refresh = await fixture.Finality.RefreshSavesAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, Guid.NewGuid(), snapshot.Revision);
        var race = refresh.Sessions.Single(s => s.Kind == SessionKind.Race);
        var pause = await fixture.Finality.DecideSaveAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, race.SessionId, Guid.NewGuid(), refresh.Revision,
            refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause before resume");
        var observation = await fixture.Finality.BeginResumeObservationAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, race.SessionId,
            Guid.NewGuid(), pause.Revision);
        await fixture.WriteResultAsync("resume-finish.xml", VerifiedSettlementFixture.RaceXml(laps: 2));
        var capture = await fixture.Finality.CaptureResumeEvidenceAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, race.SessionId,
            Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        await fixture.Finality.AssessNormalFinalityAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, race.SessionId, Guid.NewGuid(), capture.Revision);
        var branch = Assert.Single((await fixture.LoadAsync()).Finality!.Branches);
        var runId = (await fixture.LoadAsync()).ActiveExecution!.RunId;
        var leafPath = fixture.Evidence.ArchivePathFor(runId, branch.LeafSha256);
        await File.AppendAllTextAsync(leafPath, "<!-- tampered resume leaf -->");
        var before = await fixture.SnapshotBytesAsync();

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
        Assert.NotNull((await fixture.LoadAsync()).ActiveBinding);
    }

    [Fact]
    public async Task Recomputed_receipt_fingerprint_cannot_hide_a_wrong_safety_ledger()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var snapshot = await fixture.LoadAsync();
        var receipt = Assert.Single(snapshot.Verified!.Receipts);
        var tampered = receipt with
        {
            SafetyRecords = [new SafetyRecord(SafetyRecordKind.Corner)],
            RequestFingerprint = string.Empty
        };
        tampered = tampered with
        {
            FactsDigest = OfficialVerifiedFingerprints.FactsDigest(tampered.Kind, tampered.SafetyRecords,
                tampered.HasFinalDnf, tampered.RaceFinished, tampered.ClassPosition)
        };
        tampered = tampered with { RequestFingerprint = OfficialVerifiedFingerprints.Receipt(tampered) };

        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        var jsonReceipt = node["verified"]!["receipts"]![0]!;
        jsonReceipt["safetyRecords"] = new JsonArray(new JsonObject { ["kind"] = "Corner" });
        jsonReceipt["factsDigest"] = tampered.FactsDigest;
        jsonReceipt["requestFingerprint"] = tampered.RequestFingerprint;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Missing_safety_ledger_entry_cannot_be_hidden_by_a_valid_receipt()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        node["safetyLedger"] = new JsonArray();
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Legacy_unlinked_final_dnf_decision_is_readable_but_never_adopted()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml("DNF", 4));
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var decision = await fixture.DecideFinalDnfAsync(SessionKind.Race);
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var original = Assert.Single((await fixture.LoadAsync()).Finality!.SaveDecisions);
        var legacy = original with
        {
            EvidenceLinkVersion = null, ReviewId = null, ReviewSubjectFingerprint = null,
            ReviewVersion = null, EvidenceSha256 = null, EvidenceLength = null, DecisionId = string.Empty
        };
        legacy = legacy with { DecisionId = OfficialFinalityFingerprints.SaveDecision(legacy) };
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        var jsonDecision = node["finality"]!["saveDecisions"]![0]!;
        foreach (var field in new[]
                 {
                     "evidenceLinkVersion", "reviewId", "reviewSubjectFingerprint", "reviewVersion",
                     "evidenceSha256", "evidenceLength"
                 })
            jsonDecision.AsObject().Remove(field);
        jsonDecision["decisionId"] = legacy.DecisionId;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        Assert.NotNull((await fixture.LoadAsync()).Finality); // legacy shape remains readable

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("legacy", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Leased_vehicle_and_duration_are_checked_against_the_frozen_setup()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.Document("Qualify1", 10, classPosition: 2)
                : VerifiedSettlementFixture.RaceXml());
        var before = await fixture.SnapshotBytesAsync();
        var wrongDuration = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Blocked, wrongDuration.Status);
        Assert.Contains("configuration", wrongDuration.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());

        using var vehicleFixture = await VerifiedSettlementFixture.CreateAsync(
            Path.Combine(_root, "vehicle"), kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.Document("Qualify1", 5, classPosition: 2,
                    vehicleFile: "wrong.VEH")
                : VerifiedSettlementFixture.RaceXml());
        var vehicleBefore = await vehicleFixture.SnapshotBytesAsync();
        var wrongVehicle = await vehicleFixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Blocked, wrongVehicle.Status);
        Assert.Contains("vehicle", wrongVehicle.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(vehicleBefore, await vehicleFixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Evidence_bound_acceptance_allows_only_the_evaluated_configuration_anomaly()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.Document("Qualify1", 10, classPosition: 2)
                : VerifiedSettlementFixture.RaceXml());
        var snapshot = await fixture.LoadAsync();
        var review = snapshot.Reviews.Single(r => r.Context.SessionId == fixture.QualifyingSession);
        var reviews = new OfficialReviewService(fixture.Store, fixture.Evidence,
            () => VerifiedSettlementFixture.Now.AddMinutes(2));
        var verified = await reviews.VerifyAsync(VerifiedSettlementFixture.Career, review.Id, snapshot.Revision);
        Assert.Contains(verified.Evaluation!.Issues, i =>
            i.Code == OfficialReviewIssueCode.ConfigurationMismatch && i.Field == "Length");
        var current = await fixture.LoadAsync();
        var decision = await reviews.DecideAsync(VerifiedSettlementFixture.Career,
            new OfficialReviewDecisionRequest(Guid.NewGuid(), verified.Id, verified.SubjectFingerprint,
                verified.Evaluation.Fingerprint, verified.Version, current.Revision,
                OfficialReviewDecisionKind.AcceptAnomalies, "accept reviewed qualifying duration anomaly"));
        Assert.Equal(OfficialReviewDecisionKind.AcceptAnomalies, decision.Kind);
        var end = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, end.Status);
        var settlement = await fixture.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, settlement.Status);
    }

    [Fact]
    public async Task Recomputed_receipt_cannot_change_a_goal_outcome_without_reevaluation_failure()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml(classPosition: 4));
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        await fixture.SettleRaceAsync();
        var snapshot = await fixture.LoadAsync();
        var receipt = snapshot.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        var win = receipt.Goals.Single(g => g.Predicate.Kind == GoalPredicateKind.ClassPositionAtMost
            && g.Predicate.ClassPosition == 1);
        Assert.Equal("NotMet", win.Status);
        var tamperedGoals = receipt.Goals.Select(g => g.GoalId == win.GoalId
            ? g with { Status = "Met" } : g).ToImmutableArray();
        var tamperedMet = tamperedGoals.Where(g => g.Status == "Met").Select(g => g.GoalId)
            .OrderBy(g => g.Value, StringComparer.Ordinal).ToImmutableArray();
        var tampered = receipt with
        {
            Goals = tamperedGoals, GoalsMet = tamperedMet, RequestFingerprint = string.Empty
        };
        tampered = tampered with { RequestFingerprint = OfficialVerifiedFingerprints.Receipt(tampered) };

        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        var receiptIndex = snapshot.Verified.Receipts.IndexOf(receipt);
        var jsonReceipt = node["verified"]!["receipts"]![receiptIndex]!;
        foreach (var goalNode in jsonReceipt["goals"]!.AsArray())
            if (goalNode!["goalId"]!["value"]!.GetValue<string>() == win.GoalId.Value)
                goalNode["status"] = "Met";
        jsonReceipt["goalsMet"] = new JsonArray(tamperedMet
            .Select(id => (JsonNode)new JsonObject { ["value"] = id.Value }).ToArray());
        jsonReceipt["requestFingerprint"] = tampered.RequestFingerprint;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Receipt_required_sessions_must_equal_the_frozen_binding_exactly()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        await fixture.SettleRaceAsync();
        var snapshot = await fixture.LoadAsync();
        var receipt = snapshot.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        var raceOnly = new[] { new OfficialSessionBinding(receipt.SessionId, SessionKind.Race) };
        var tampered = receipt with { RequiredSessions = raceOnly.ToImmutableArray(), RequestFingerprint = string.Empty };
        tampered = tampered with { RequestFingerprint = OfficialVerifiedFingerprints.Receipt(tampered) };
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        var raceIndex = snapshot.Verified.Receipts.IndexOf(receipt);
        node["verified"]!["receipts"]![raceIndex]!["requiredSessions"] = new JsonArray(
            new JsonObject
            {
                ["sessionId"] = new JsonObject { ["value"] = receipt.SessionId.Value },
                ["kind"] = "Race"
            });
        node["verified"]!["receipts"]![raceIndex]!["requestFingerprint"] = tampered.RequestFingerprint;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Verified_goals_must_remain_claimed_by_the_career()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.AssessRaceFinalityAsync();
        await fixture.SettleRaceAsync();
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        node["claimedGoals"] = new JsonArray();
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Rehashed_resume_branch_rollback_is_blocked_by_reconstruction()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var (branch, _) = await fixture.CreateResumeBranchAsync();
        var snapshot = await fixture.LoadAsync();
        var finality = Assert.Single(snapshot.Finality!.Finalities);
        var tamperedBranch = branch with { DerivationDigest = new string('0', 64), BranchId = string.Empty };
        tamperedBranch = tamperedBranch with
        {
            BranchId = OfficialFinalityFingerprints.Branch(tamperedBranch)
        };
        var tamperedFinality = finality with
        {
            BranchId = tamperedBranch.BranchId,
            DerivationDigest = tamperedBranch.DerivationDigest,
            FinalityId = string.Empty
        };
        tamperedFinality = tamperedFinality with
        {
            FinalityId = OfficialFinalityFingerprints.Finality(tamperedFinality)
        };
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        var branchIndex = 0; // the fixture retains exactly one selected branch
        node["finality"]!["branches"]![branchIndex]!["derivationDigest"] = tamperedBranch.DerivationDigest;
        node["finality"]!["branches"]![branchIndex]!["branchId"] = tamperedBranch.BranchId;
        node["finality"]!["finalities"]![0]!["branchId"] = tamperedFinality.BranchId;
        node["finality"]!["finalities"]![0]!["derivationDigest"] = tamperedFinality.DerivationDigest;
        node["finality"]!["finalities"]![0]!["finalityId"] = tamperedFinality.FinalityId;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();
        Assert.NotNull((await fixture.LoadAsync()).Finality);

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("resume", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Rehashed_final_dnf_link_to_the_wrong_review_evidence_is_rejected()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml("DNF", 4));
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        await fixture.DecideFinalDnfAsync(SessionKind.Race);
        var snapshot = await fixture.LoadAsync();
        var decision = Assert.Single(snapshot.Finality!.SaveDecisions);
        var tampered = decision with { EvidenceSha256 = new string('0', 64), DecisionId = string.Empty };
        tampered = tampered with { DecisionId = OfficialFinalityFingerprints.SaveDecision(tampered) };
        var node = JsonNode.Parse(await File.ReadAllTextAsync(fixture.SnapshotPath))!;
        node["finality"]!["saveDecisions"]![0]!["evidenceSha256"] = tampered.EvidenceSha256;
        node["finality"]!["saveDecisions"]![0]!["decisionId"] = tampered.DecisionId;
        await File.WriteAllTextAsync(fixture.SnapshotPath, node.ToJsonString());
        var edited = await fixture.SnapshotBytesAsync();

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(edited, await fixture.SnapshotBytesAsync());
    }

    [Fact]
    public async Task Normal_finish_candidate_cannot_receive_a_final_dnf_decision()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var result = await fixture.DecideFinalDnfAsync(SessionKind.Race);
        Assert.Equal(OfficialFinalityStatus.Blocked, result.Status);
        Assert.Contains("DNF", result.Reason, StringComparison.OrdinalIgnoreCase);
        var after = await fixture.LoadAsync();
        Assert.Empty(after.Finality?.SaveDecisions ?? []);
        Assert.NotNull(after.ActiveBinding);
    }

    [Fact]
    public async Task Dnf_decision_with_missing_safety_facts_is_retained_without_settlement()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.Document("Race", 10, classPosition: 4,
                    finishStatus: "DNF", carClass: null));
        var decision = await fixture.DecideFinalDnfAsync(SessionKind.Race);
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var snapshot = await fixture.LoadAsync();
        Assert.Single(snapshot.Finality!.SaveDecisions);
        Assert.Empty(snapshot.Verified?.Receipts ?? []);
        Assert.NotNull(snapshot.ActiveBinding);
    }

    [Fact]
    public async Task Resumed_qualifying_uses_the_persisted_branch_for_q_end_and_receipt()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var (branch, _) = await fixture.CreateResumeBranchAsync(SessionKind.Qualifying,
            VerifiedSettlementFixture.Document("Qualify1", 5, 2, laps: 2), assessFinality: false);
        Assert.Equal(2, branch.Evidence.Length);
        var end = await fixture.RecordQualifyingEndAsync();
        Assert.True(end.Status == OfficialQualifyingEndStatus.Applied, end.Reason);
        var q = await fixture.SettleQualifyingAsync();
        Assert.True(q.Status == OfficialSettlementStatus.Applied, q.Reason);
        var snapshot = await fixture.LoadAsync();
        var qEnd = Assert.Single(snapshot.Verified!.QualifyingEnds);
        Assert.Equal(branch.BranchId, qEnd.ResumeBranchId);
        Assert.Equal(branch.LeafSha256, qEnd.EvidenceSha256);
        var receipt = Assert.Single(snapshot.Verified.Receipts);
        Assert.Equal(2, receipt.Evidence.Length);
        Assert.Equal(branch.LeafSha256, receipt.Evidence[^1].Sha256);
        Assert.Equal(ResultState.None, receipt.Result);
        Assert.NotNull(snapshot.ActiveBinding);
    }

    [Fact]
    public async Task Save_progress_then_resumed_terminal_dnf_keeps_history_and_links_the_leaf()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml());
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var (branch, _) = await fixture.CreateResumeBranchAsync(SessionKind.Race,
            VerifiedSettlementFixture.RaceXml("DNF", 4, laps: 2), assessFinality: false);
        File.Delete(Path.Combine(fixture.SaveRoot, "Race Weekend Saves", "mid-race.json"));
        var snapshot = await fixture.LoadAsync();
        var refresh = await fixture.Finality.RefreshSavesAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, Guid.NewGuid(), snapshot.Revision);
        var race = refresh.Sessions.Single(s => s.Kind == SessionKind.Race);
        Assert.True(race.CanConfirmFinalDnf, race.Reason);
        var decision = await fixture.Finality.DecideSaveAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, race.SessionId, Guid.NewGuid(), refresh.Revision,
            refresh.RefreshId!, OfficialSaveDecisionKind.FinalDnf, "resumed terminal DNF");
        Assert.True(decision.Status == OfficialFinalityStatus.Applied, decision.Reason);

        var state = await fixture.LoadAsync();
        Assert.Equal(2, state.Finality!.SaveDecisions.Count(d => d.SessionId == race.SessionId));
        var linked = state.Finality.SaveDecisions.Single(d => d.Decision == OfficialSaveDecisionKind.FinalDnf);
        Assert.Equal(branch.BranchId, linked.ResumeBranchId);
        Assert.Equal(branch.LeafSha256, linked.EvidenceSha256);

        var result = await fixture.SettleRaceAsync();
        Assert.True(result.Status == OfficialSettlementStatus.Applied, result.Reason);
        Assert.Equal(ResultState.Dnf, result.Result);
        var after = await fixture.LoadAsync();
        var receipt = after.Verified!.Receipts.Single(r => r.Kind == SessionKind.Race);
        Assert.Equal(branch.BranchId, receipt.FinalityProof!.BranchId);
        Assert.Equal(branch.LeafSha256, receipt.Evidence[^1].Sha256);
        Assert.Equal(4, after.SafetyLedger.Single(e => e.SessionId == fixture.RaceSession)
            .Settlement.Diagnostics.DnfExtraX);
    }

    [Fact]
    public async Task Accepted_base_anomaly_cannot_authorize_the_different_resume_leaf()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root,
            kind => kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.Document("Race", 10, classPosition: 1,
                    laps: 1, trackVenue: "Other Venue"));
        await fixture.RecordQualifyingEndAsync();
        await fixture.SettleQualifyingAsync();
        var snapshot = await fixture.LoadAsync();
        var review = snapshot.Reviews.Single(r => r.Context.SessionId == fixture.RaceSession);
        var reviews = new OfficialReviewService(fixture.Store, fixture.Evidence,
            () => VerifiedSettlementFixture.Now.AddMinutes(2));
        var verified = await reviews.VerifyAsync(VerifiedSettlementFixture.Career, review.Id, snapshot.Revision);
        Assert.Contains(verified.Evaluation!.Issues, i =>
            i.Code == OfficialReviewIssueCode.ConfigurationMismatch && i.Field == "Track");
        var current = await fixture.LoadAsync();
        await reviews.DecideAsync(VerifiedSettlementFixture.Career,
            new OfficialReviewDecisionRequest(Guid.NewGuid(), verified.Id, verified.SubjectFingerprint,
                verified.Evaluation.Fingerprint, verified.Version, current.Revision,
                OfficialReviewDecisionKind.AcceptAnomalies, "accept base track anomaly"));
        await fixture.CreateResumeBranchAsync(SessionKind.Race,
            VerifiedSettlementFixture.Document("Race", 10, classPosition: 1, laps: 2,
                trackVenue: "Other Venue"));
        var before = await fixture.SnapshotBytesAsync();

        var result = await fixture.SettleRaceAsync();
        Assert.Equal(OfficialSettlementStatus.Blocked, result.Status);
        Assert.Contains("acceptance", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
        Assert.NotNull((await fixture.LoadAsync()).ActiveBinding);
    }

    [Fact]
    public async Task Resumed_qualifying_terminal_dnf_uses_the_branch_and_stays_terminal()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var (branch, _) = await fixture.CreateResumeBranchAsync(SessionKind.Qualifying,
            VerifiedSettlementFixture.Document("Qualify1", 5, 2, finishStatus: "DNF", laps: 2),
            assessFinality: false);
        File.Delete(Path.Combine(fixture.SaveRoot, "Race Weekend Saves", "mid-race.json"));
        var snapshot = await fixture.LoadAsync();
        var refresh = await fixture.Finality.RefreshSavesAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, Guid.NewGuid(), snapshot.Revision);
        var qualifying = refresh.Sessions.Single(s => s.Kind == SessionKind.Qualifying);
        Assert.True(qualifying.CanConfirmFinalDnf, qualifying.Reason);
        var decision = await fixture.Finality.DecideSaveAsync(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, qualifying.SessionId, Guid.NewGuid(), refresh.Revision,
            refresh.RefreshId!, OfficialSaveDecisionKind.FinalDnf, "resumed qualifying DNF");
        Assert.True(decision.Status == OfficialFinalityStatus.Applied, decision.Reason);

        var result = await fixture.SettleQualifyingAsync();
        Assert.True(result.Status == OfficialSettlementStatus.Applied, result.Reason);
        Assert.Equal(ResultState.Dnf, result.Result);
        var after = await fixture.LoadAsync();
        var receipt = Assert.Single(after.Verified!.Receipts);
        Assert.Equal(SessionKind.Qualifying, receipt.Kind);
        Assert.Equal(branch.BranchId, receipt.FinalityProof!.BranchId);
        Assert.Equal(branch.LeafSha256, receipt.Evidence[^1].Sha256);
        Assert.DoesNotContain(after.Verified.Receipts, r => r.Kind == SessionKind.Race);
        Assert.Single(after.Verified.CompletedAttempts);
        Assert.Null(after.ActiveBinding);
        Assert.Null(after.Finality);
    }

    [Fact]
    public async Task Resumed_qualifying_receipt_feeds_race_terminal_audit_and_restart_replay()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var (qBranch, _) = await fixture.CreateResumeBranchAsync(SessionKind.Qualifying,
            VerifiedSettlementFixture.Document("Qualify1", 5, 2, laps: 2), assessFinality: false);
        await fixture.RecordQualifyingEndAsync();
        var q = await fixture.SettleQualifyingAsync();
        Assert.True(q.Status == OfficialSettlementStatus.Applied, q.Reason);
        var qReceipt = (await fixture.LoadAsync()).Verified!.Receipts.Single(r => r.Kind == SessionKind.Qualifying);
        Assert.Equal(2, qReceipt.Evidence.Length);

        await fixture.AssessRaceFinalityAsync();
        var raceRequest = Guid.NewGuid();
        var race = await fixture.SettleRaceAsync(raceRequest);
        Assert.True(race.Status == OfficialSettlementStatus.Applied, race.Reason);
        var after = await fixture.LoadAsync();
        var audit = Assert.Single(after.Verified!.CompletedAttempts);
        Assert.Equal(ResultState.Finished, audit.Outcome);
        Assert.Equal(qBranch.BranchId,
            after.Verified.QualifyingEnds.Single().ResumeBranchId);
        Assert.Equal(qReceipt.RequestFingerprint,
            after.Verified.Receipts.Single(r => r.Kind == SessionKind.Race).QualifyingReceiptId);

        var replayStore = new OfficialCareerStore(fixture.Root);
        var replay = await new OfficialSettlementService(replayStore, new LmuEvidenceStore(fixture.Root),
            () => VerifiedSettlementFixture.Now.AddMinutes(30))
            .SettleAsync(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId,
                fixture.RaceSession, raceRequest, 999);
        Assert.Equal(OfficialSettlementStatus.Replayed, replay.Status);
        Assert.Equal(after.Revision, (await replayStore.LoadAsync(
            VerifiedSettlementFixture.Career))!.Revision);
    }

    [Fact]
    public async Task Q_end_rejects_wrong_execution_or_session_context_without_rewrite()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var snapshot = await fixture.LoadAsync();
        var execution = snapshot.ActiveExecution!;
        var raceSession = fixture.Binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
        var started = new DateTimeOffset(execution.RequestedAtUtc);
        var observations = new[]
        {
            new LmuSessionLifecycleObservation(LmuSessionPhase.Qualifying, "q",
                started.AddMinutes(1), "test-lifecycle", LmuLifecycleDigest.Of("q")),
            new LmuSessionLifecycleObservation(LmuSessionPhase.Race, "r",
                started.AddMinutes(5), "test-lifecycle", LmuLifecycleDigest.Of("r"))
        };
        var wrongRun = QToRaceLifecycleEvaluator.Evaluate(observations,
            new QToRaceLifecycleContext(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId,
                fixture.QualifyingSession, raceSession, "wrong-run", execution.Eligibility!.Fingerprint, started));
        var wrongSession = QToRaceLifecycleEvaluator.Evaluate(observations,
            new QToRaceLifecycleContext(VerifiedSettlementFixture.Career, fixture.Binding.AttemptId,
                fixture.QualifyingSession, new SessionId("wrong-race"), execution.RunId,
                execution.Eligibility.Fingerprint, started));
        Assert.Equal(QToRaceLifecycleState.Observed, wrongRun.State);
        Assert.Equal(QToRaceLifecycleState.Observed, wrongSession.State);
        var before = await fixture.SnapshotBytesAsync();

        var runResult = await fixture.QualifyingEnd.RecordQualifyingEndAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, wrongRun));
        var sessionResult = await fixture.QualifyingEnd.RecordQualifyingEndAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, wrongSession));
        Assert.Equal(OfficialQualifyingEndStatus.Blocked, runResult.Status);
        Assert.Equal(OfficialQualifyingEndStatus.Blocked, sessionResult.Status);
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
    }

    private sealed class HookedStore(string directory) : OfficialCareerStore(directory)
    {
        internal bool Fail { get; set; }
        internal bool AfterPromotion { get; set; }

        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            if (Fail && !AfterPromotion) throw new IOException("verified settlement fault before promotion");
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (Fail && AfterPromotion) throw new IOException("verified settlement fault after promotion");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
