using System.Collections.Immutable;
using System.Reflection;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Settlement.RealFacts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Facts;

public sealed class VerifiedSettlementFactsBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "career-facts-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Valid_archive_preserves_hash_length_reader_version_safety_and_observations()
    {
        var lease = await FactsTestData.LeaseAsync(_root, FactsTestData.Document());
        try
        {
            var facts = VerifiedSettlementFactsBuilder.Build(
                FactsTestData.Binding(), FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.True(facts.IsReady);
            Assert.Empty(facts.Issues);
            Assert.Equal(RealFactsVersions.ReaderVersion, facts.ReaderVersion);
            Assert.Equal(SessionKind.Race, facts.Kind);
            Assert.Equal("GT3", facts.CarClass);
            Assert.Equal("Finished Normally", facts.FinishStatus);
            Assert.Equal(3, facts.ClassPosition);
            Assert.Equal(1, facts.CompletedLapCount);
            Assert.Equal("CCC", FactsTestData.Sequence(facts.SafetyRecords));

            var evidence = Assert.Single(facts.Evidence);
            Assert.Equal(lease.Sha256, evidence.Sha256);
            Assert.Equal(lease.Length, evidence.Length);
            Assert.Equal(RealFactsVersions.ReaderVersion, evidence.ReaderVersion);
            Assert.True(evidence.IsReady);
            Assert.Empty(evidence.ReadinessIssues);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Missing_class_position_stays_unknown_and_never_falls_back_to_overall_position()
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(classPosition: null, overallPosition: "1"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.FinishGoal, "Finish", 1, GoalPredicate.Finished()),
                new GoalDefinition(FactsTestData.ClassGoal, "Class win", 1, GoalPredicate.ClassPositionAtMost(3))
            };
            var binding = FactsTestData.Binding(SessionKind.Race, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.True(facts.IsReady);
            Assert.Null(facts.ClassPosition);

            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            var finish = evaluation.Goals.Single(goal => goal.GoalId == FactsTestData.FinishGoal);
            var classGoal = evaluation.Goals.Single(goal => goal.GoalId == FactsTestData.ClassGoal);
            Assert.Equal(GoalEvaluationStatus.Met, finish.Status);
            Assert.Equal(GoalEvaluationStatus.Unknown, classGoal.Status);
            Assert.Equal(GoalEvaluationReason.MissingClassPosition, classGoal.Reason);
            Assert.True(evaluation.HasUnknown);
            Assert.Equal(FactsTestData.FinishGoal, Assert.Single(evaluation.MetGoalIds));
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Session_kind_mismatch_fails_closed_and_blocks_goal_evaluation()
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(sessionTag: "Qualify", classPosition: "1"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.ClassGoal, "Class win", 1, GoalPredicate.ClassPositionAtMost(1))
            };
            var binding = FactsTestData.Binding(SessionKind.Race, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.EvidenceKindMismatch, facts.Issues);
            Assert.Equal(SessionKind.Qualifying, facts.Kind);
            Assert.Empty(facts.SafetyRecords);

            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            var goal = Assert.Single(evaluation.Goals);
            Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status);
            Assert.Equal(GoalEvaluationReason.FactsNotReady, goal.Reason);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Non_gt3_observed_class_fails_closed_for_gt3_scope()
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(carClass: "GT4", classPosition: "1"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.ClassGoal, "Class win", 1, GoalPredicate.ClassPositionAtMost(1))
            };
            var binding = FactsTestData.Binding(SessionKind.Race, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.UnsupportedObservedCarClass, facts.Issues);
            Assert.Equal("GT4", facts.CarClass);
            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(evaluation.Goals).Status);
            Assert.Empty(evaluation.MetGoalIds);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_or_blank_observed_class_fails_closed_and_never_reaches_met(string? carClass)
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(carClass: carClass, classPosition: "1"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.ClassGoal, "Class win", 1, GoalPredicate.ClassPositionAtMost(1))
            };
            var binding = FactsTestData.Binding(SessionKind.Race, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.MissingObservedCarClass, facts.Issues);
            Assert.Null(facts.CarClass);
            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(evaluation.Goals).Status);
            Assert.Empty(evaluation.MetGoalIds);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Valid_gt3_qualifying_archive_is_ready_and_awards_no_stars()
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(sessionTag: "Qualify", classPosition: "1"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.ClassGoal, "Class win", 1, GoalPredicate.ClassPositionAtMost(1))
            };
            var binding = FactsTestData.Binding(SessionKind.Qualifying, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(SessionKind.Qualifying),
                FactsTestData.QualifyingSession, [lease]);

            Assert.True(facts.IsReady);
            Assert.Equal(SessionKind.Qualifying, facts.Kind);
            Assert.Equal("GT3", facts.CarClass);
            Assert.Empty(facts.Issues);

            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            var goal = Assert.Single(evaluation.Goals);
            Assert.Equal(GoalEvaluationStatus.NotMet, goal.Status);
            Assert.Equal(GoalEvaluationReason.QualifyingDoesNotAwardStars, goal.Reason);
            Assert.Empty(evaluation.MetGoalIds);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Frozen_layout_mismatch_fails_closed_without_safety_records()
    {
        var lease = await FactsTestData.LeaseAsync(_root, FactsTestData.Document());
        try
        {
            var execution = FactsTestData.Execution(
                requiredTrackData: @"C:\LMU\Installed\Locations\Other\layoutOther.mas");
            var facts = VerifiedSettlementFactsBuilder.Build(
                FactsTestData.Binding(), execution, FactsTestData.RaceSession, [lease]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.RealFactsNotReady, facts.Issues);
            Assert.Empty(facts.SafetyRecords);
            var evidence = Assert.Single(facts.Evidence);
            Assert.False(evidence.IsReady);
            Assert.Contains(RealFactsIssue.LayoutMismatch, evidence.ReadinessIssues);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Dnf_observation_produces_no_stars_and_no_extra_4x()
    {
        var lease = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(finishStatus: "DNF", classPosition: "2",
                stream: "<Stream><Incident et=\"60\">Player(0) reported contact (1) with Immovable</Incident></Stream>"));
        try
        {
            var goals = new[]
            {
                new GoalDefinition(FactsTestData.FinishGoal, "Finish", 1, GoalPredicate.Finished()),
                new GoalDefinition(FactsTestData.ClassGoal, "Class podium", 1, GoalPredicate.ClassPositionAtMost(3))
            };
            var binding = FactsTestData.Binding(SessionKind.Race, goals);
            var facts = VerifiedSettlementFactsBuilder.Build(
                binding, FactsTestData.Execution(), FactsTestData.RaceSession, [lease]);

            Assert.True(facts.IsReady);
            Assert.Equal("DNF", facts.FinishStatus);
            // Ordered records are corners plus the actual contact x only. No extra 4x is appended.
            Assert.Equal("CCCXX", FactsTestData.Sequence(facts.SafetyRecords));
            Assert.Equal(2, facts.SafetyRecords.Count(record => record.Kind == SafetyRecordKind.X));

            var evaluation = GoalEvaluator.Evaluate(goals, facts.ToGoalEvaluationFacts());
            Assert.All(evaluation.Goals, goal =>
            {
                Assert.Equal(GoalEvaluationStatus.NotMet, goal.Status);
                Assert.Equal(GoalEvaluationReason.RaceDidNotFinish, goal.Reason);
            });
            Assert.Empty(evaluation.MetGoalIds);
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Multiple_leases_are_not_concatenated_and_remain_not_ready()
    {
        var first = await FactsTestData.LeaseAsync(_root, FactsTestData.Document());
        var second = await FactsTestData.LeaseAsync(_root, FactsTestData.Document());
        try
        {
            var facts = VerifiedSettlementFactsBuilder.Build(
                FactsTestData.Binding(), FactsTestData.Execution(), FactsTestData.RaceSession,
                [first, second]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.UnmergedEvidenceChain, facts.Issues);
            Assert.Empty(facts.SafetyRecords);
            Assert.Equal(2, facts.Evidence.Length);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    }

    [Fact]
    public void Archive_handle_has_no_free_pairing_constructor()
    {
        var constructors = typeof(VerifiedArchiveLease).GetConstructors(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotEmpty(constructors);
        Assert.All(constructors, constructor => Assert.True(constructor.IsPrivate));
    }

    [Fact]
    public async Task Distinct_archives_keep_their_own_outcomes_and_metadata()
    {
        var finishedArchive = await FactsTestData.ArchiveAsync(_root,
            FactsTestData.Document(classPosition: "1", finishStatus: "Finished Normally"));
        var dnfArchive = await FactsTestData.ArchiveAsync(_root,
            FactsTestData.Document(classPosition: "9", finishStatus: "DNF"));
        var store = new LmuEvidenceStore(_root);
        using var finishedLease = await VerifiedArchiveLease.OpenAsync(store, finishedArchive);
        using var dnfLease = await VerifiedArchiveLease.OpenAsync(store, dnfArchive);

        var finishedFacts = VerifiedSettlementFactsBuilder.Build(
            FactsTestData.Binding(), FactsTestData.Execution(), FactsTestData.RaceSession, [finishedLease]);
        var dnfFacts = VerifiedSettlementFactsBuilder.Build(
            FactsTestData.Binding(), FactsTestData.Execution(), FactsTestData.RaceSession, [dnfLease]);

        Assert.Equal("Finished Normally", finishedFacts.FinishStatus);
        Assert.Equal(1, finishedFacts.ClassPosition);
        Assert.Equal(finishedArchive.Sha256, Assert.Single(finishedFacts.Evidence).Sha256);
        Assert.Equal("DNF", dnfFacts.FinishStatus);
        Assert.Equal(9, dnfFacts.ClassPosition);
        Assert.Equal(dnfArchive.Sha256, Assert.Single(dnfFacts.Evidence).Sha256);
    }

    [Fact]
    public async Task Incorrect_archive_sha_or_length_is_refused_at_the_handle_boundary()
    {
        var archived = await FactsTestData.ArchiveAsync(_root, FactsTestData.Document());
        var store = new LmuEvidenceStore(_root);

        var wrongHash = archived with { Sha256 = new string('0', 64) };
        var hashError = await Assert.ThrowsAsync<LmuPersistenceException>(
            () => VerifiedArchiveLease.OpenAsync(store, wrongHash));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, hashError.Error);

        var wrongLength = archived with { Length = archived.Length + 1 };
        var lengthError = await Assert.ThrowsAsync<LmuPersistenceException>(
            () => VerifiedArchiveLease.OpenAsync(store, wrongLength));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, lengthError.Error);
    }

    [Fact]
    public void IsReady_rejects_default_issue_arrays_and_missing_observation_metadata()
    {
        var evidence = new VerifiedEvidenceFacts(new string('A', 64), 10,
            RealFactsVersions.ReaderVersion, SessionKind.Race, true,
            ImmutableArray<RealFactsIssue>.Empty);
        var records = ImmutableArray.Create(new SafetyRecord(SafetyRecordKind.Corner));

        var defaultIssues = new VerifiedSettlementFacts(
            RealFactsVersions.ReaderVersion, FactsTestData.RaceSession, SessionKind.Race,
            "GT3", "Finished Normally", 1, 1, records, [evidence], default);
        Assert.False(defaultIssues.IsReady);

        var blankClass = new VerifiedSettlementFacts(
            RealFactsVersions.ReaderVersion, FactsTestData.RaceSession, SessionKind.Race,
            "", "Finished Normally", 1, 1, records, [evidence], []);
        Assert.False(blankClass.IsReady);

        var defaultReadiness = new VerifiedSettlementFacts(
            RealFactsVersions.ReaderVersion, FactsTestData.RaceSession, SessionKind.Race,
            "GT3", "Finished Normally", 1, 1, records,
            [evidence with { ReadinessIssues = default }], []);
        Assert.False(defaultReadiness.IsReady);

        var valid = new VerifiedSettlementFacts(
            RealFactsVersions.ReaderVersion, FactsTestData.RaceSession, SessionKind.Race,
            "GT3", "Finished Normally", 1, 1, records, [evidence], []);
        Assert.True(valid.IsReady);
    }

    [Fact]
    public void No_verified_lease_creates_no_facts_authority()
    {
        var facts = VerifiedSettlementFactsBuilder.Build(
            FactsTestData.Binding(), FactsTestData.Execution(), FactsTestData.RaceSession, []);

        Assert.False(facts.IsReady);
        Assert.Contains(VerifiedFactsIssue.NoVerifiedEvidence, facts.Issues);
        Assert.Empty(facts.Evidence);
        Assert.Empty(facts.SafetyRecords);
        Assert.Null(facts.ClassPosition);
        Assert.Null(facts.FinishStatus);

        var evaluation = GoalEvaluator.Evaluate(
            [new GoalDefinition(FactsTestData.FinishGoal, "Finish", 1, GoalPredicate.Finished())],
            facts.ToGoalEvaluationFacts());
        var goal = Assert.Single(evaluation.Goals);
        Assert.Equal(GoalEvaluationStatus.Unknown, goal.Status);
        Assert.Equal(GoalEvaluationReason.FactsNotReady, goal.Reason);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
