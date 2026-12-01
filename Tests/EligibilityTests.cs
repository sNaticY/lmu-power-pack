using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class EligibilityTests
{
    private static readonly EventId PrereqA = new("prereq-a");
    private static readonly EventId PrereqB = new("prereq-b");

    private static EventDefinition Event(
        LicenseGrade requiredGrade = LicenseGrade.R,
        int starsRequired = 0,
        EventId[]? prerequisites = null,
        OwnershipRequirements? ownership = null) =>
        new(
            new EventId("ev"), "Event", EventType.Single, requiredGrade, starsRequired,
            prerequisites ?? System.Array.Empty<EventId>(),
            ownership ?? OwnershipRequirements.None,
            new[] { new StageDefinition(new StageId("s1"), "s1", System.Array.Empty<GoalDefinition>()) },
            System.Array.Empty<GoalDefinition>());

    private static EligibilityResult Evaluate(
        EventDefinition ev,
        LicenseGrade grade = LicenseGrade.R,
        int globalStars = 0,
        params EventId[] starred) =>
        EligibilityEvaluator.Evaluate(ev, grade, globalStars, new HashSet<EventId>(starred), Ownership.Empty);

    [Fact]
    public void All_conditions_met_is_eligible()
    {
        var ev = Event(LicenseGrade.D, 1, new[] { PrereqA });
        var result = Evaluate(ev, LicenseGrade.D, 5, PrereqA);
        Assert.True(result.IsEligible);
        Assert.Empty(result.Reasons);
    }

    [Fact]
    public void No_prereq_exempts_prerequisite_condition()
    {
        var ev = Event(LicenseGrade.R, 0, prerequisites: null);
        var result = Evaluate(ev, LicenseGrade.R, 0);
        Assert.True(result.IsEligible);
        Assert.Empty(result.Reasons);
    }

    [Fact]
    public void Prereq_or_group_any_one_star_satisfies()
    {
        var ev = Event(LicenseGrade.R, 0, new[] { PrereqA, PrereqB });
        // Only PrereqB has a claimed star; PrereqA has none.
        var result = Evaluate(ev, LicenseGrade.R, 0, PrereqB);
        Assert.True(result.IsEligible);
    }

    [Fact]
    public void Prereq_none_starred_is_locked()
    {
        var ev = Event(LicenseGrade.R, 0, new[] { PrereqA, PrereqB });
        var result = Evaluate(ev, LicenseGrade.R, 0);
        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Prerequisite, result.Reasons);
    }

    [Fact]
    public void Grade_insufficient_is_locked()
    {
        var ev = Event(LicenseGrade.C);
        var result = Evaluate(ev, LicenseGrade.D);
        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Grade, result.Reasons);
    }

    [Fact]
    public void Stars_insufficient_is_locked()
    {
        var ev = Event(LicenseGrade.R, 5);
        var result = Evaluate(ev, LicenseGrade.R, 2);
        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Stars, result.Reasons);
    }

    [Fact]
    public void Multiple_failures_report_distinct_reasons()
    {
        var ev = Event(LicenseGrade.C, 5, new[] { PrereqA }, OwnershipRequirements.Of(dlc: new[] { "pack-x" }));
        var result = Evaluate(ev, LicenseGrade.R, 0);
        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Grade, result.Reasons);
        Assert.Contains(LockReason.Stars, result.Reasons);
        Assert.Contains(LockReason.Prerequisite, result.Reasons);
        Assert.Contains(LockReason.Dlc, result.Reasons);
        Assert.Equal(result.Reasons.Count, result.Reasons.Distinct().Count());
    }
}
