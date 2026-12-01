using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Content;

public sealed class AuthoredFactsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly SessionId QualifyingSession = new("authored-q-session");
    private static readonly SessionId RaceSession = new("authored-r-session");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "authored-content-facts-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Authored_LMGT3_profile_maps_to_observed_GT3_for_ready_Q_and_R_facts()
    {
        var content = TestEventContent.Content;
        var execution = Execution(content, out var binding);
        var qualifying = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(sessionTag: "Qualify", classPosition: "1", carClass: "GT3"));
        var race = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(sessionTag: "Race", classPosition: "2", carClass: "GT3"));
        try
        {
            Assert.Equal("LMGT3", execution.Setup.CarClass);
            Assert.True(ReviewedScoringClassMapping.TryMap(execution.Setup.CarClass, out var mappedClass));
            Assert.Equal("GT3", mappedClass);

            var qualifyingFacts = VerifiedSettlementFactsBuilder.Build(
                binding, execution, QualifyingSession, [qualifying]);
            var raceFacts = VerifiedSettlementFactsBuilder.Build(
                binding, execution, RaceSession, [race]);

            Assert.True(qualifyingFacts.IsReady);
            Assert.Equal(SessionKind.Qualifying, qualifyingFacts.Kind);
            Assert.Equal("GT3", qualifyingFacts.CarClass);
            Assert.Empty(qualifyingFacts.Issues);

            Assert.True(raceFacts.IsReady);
            Assert.Equal(SessionKind.Race, raceFacts.Kind);
            Assert.Equal("GT3", raceFacts.CarClass);
            Assert.Empty(raceFacts.Issues);

            var qualifyingEvaluation = GoalEvaluator.Evaluate(
                content.Frozen.Stages.SelectMany(stage => stage.Goals), qualifyingFacts.ToGoalEvaluationFacts());
            Assert.All(qualifyingEvaluation.Goals, goal =>
                Assert.Equal(GoalEvaluationStatus.NotMet, goal.Status));
            Assert.Empty(qualifyingEvaluation.MetGoalIds);

            var raceEvaluation = GoalEvaluator.Evaluate(
                content.Frozen.Stages.SelectMany(stage => stage.Goals), raceFacts.ToGoalEvaluationFacts());
            Assert.Equal(GoalEvaluationStatus.Met,
                raceEvaluation.Goals.Single(goal => goal.GoalId == TestEventContent.FinishGoal).Status);
            Assert.Equal(GoalEvaluationStatus.Met,
                raceEvaluation.Goals.Single(goal => goal.GoalId == TestEventContent.PodiumGoal).Status);
            Assert.Equal(GoalEvaluationStatus.NotMet,
                raceEvaluation.Goals.Single(goal => goal.GoalId == TestEventContent.WinGoal).Status);
        }
        finally
        {
            qualifying.Dispose();
            race.Dispose();
        }
    }

    [Fact]
    public async Task Unknown_native_class_is_blocked_even_when_observed_xml_is_GT3()
    {
        var content = TestEventContent.Content;
        var execution = Execution(content, out var binding);
        execution = execution with { Setup = execution.Setup with { CarClass = "GTE" } };
        var race = await FactsTestData.LeaseAsync(_root,
            FactsTestData.Document(sessionTag: "Race", classPosition: "1", carClass: "GT3"));
        try
        {
            var facts = VerifiedSettlementFactsBuilder.Build(binding, execution, RaceSession, [race]);

            Assert.False(facts.IsReady);
            Assert.Contains(VerifiedFactsIssue.UnsupportedFrozenCarClass, facts.Issues);
            Assert.Equal("GT3", facts.CarClass);
        }
        finally
        {
            race.Dispose();
        }
    }

    private static OfficialRunExecution Execution(
        EventContent content, out OfficialAttemptBinding binding)
    {
        binding = new OfficialAttemptBinding(
            new CareerId("authored-content-career"),
            content.Definition.Id,
            new AttemptId("authored-content-attempt"),
            content.Definition.Stages[0].Id,
            OfficialEntryIntent.LoadWeekend,
            Now.UtcDateTime,
            content.Frozen,
            new string('A', 64),
            [
                new OfficialSessionBinding(QualifyingSession, SessionKind.Qualifying),
                new OfficialSessionBinding(RaceSession, SessionKind.Race)
            ]);

        var reviewed = new ReviewedMapping(
            content.Execution.TrackAssetId,
            content.Execution.CarAssetId,
            FactsTestData.TrackData,
            "TEST_REVIEWED_SCENE",
            content.Execution.CarAssetId + ".VEH",
            "explicit isolated reviewed mapping; no automatic inference");
        var mapping = content.ResolveExecutionMapping(reviewed);
        Assert.True(mapping.IsReady);

        var setup = OfficialRunSetup.Capture(content.Execution.ToWeekendSetupRequest());
        var baseline = new OfficialSaveBaselineRecord(
            @"C:\saves", DateTimeOffset.UnixEpoch, [], new string('B', 64),
            "lmu-save-match-v1", true, []);
        var saveSessions = content.Execution.Sessions
            .Select(session => new OfficialSaveSessionMapping(
                session.Kind, "scene", "car", session.Length.TotalMinutes,
                content.Execution.CarAssetId))
            .ToImmutableArray();
        var eligibility = new OfficialExecutionEligibility(
            OfficialFinalityVersions.ProtocolVersion, @"C:\saves", "mapping-v1",
            "config-digest", "Player", content.Execution.CarAssetId + ".VEH",
            baseline, saveSessions, mapping.Layout, new string('C', 64));
        return new OfficialRunExecution(
            binding.AttemptId, "authored-content-run", Now.UtcDateTime, setup,
            new string('D', 64), false, null, eligibility);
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
