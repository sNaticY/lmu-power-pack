using System.Collections.Generic;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class ReachabilityTests
{
    private static readonly IReadOnlyList<EventDefinition> Events = SyntheticFixture.BuildEvents();

    private static ReachabilityResult Reach(EventId target, LicenseGrade grade, Ownership owned) =>
        Reachability.Evaluate(target, Events, grade, owned);

    [Fact]
    public void Free_chain_is_reachable()
    {
        var r = Reach(SyntheticFixture.Championship, LicenseGrade.A, SyntheticFixture.FreeOwnership);
        Assert.True(r.Reachable);
        Assert.Contains(SyntheticFixture.Rookie, r.ReachableEvents);
        Assert.Contains(SyntheticFixture.Mid, r.ReachableEvents);
        Assert.Contains(SyntheticFixture.Advanced, r.ReachableEvents);
    }

    [Fact]
    public void Merge_reachable_via_free_prereq_without_dlc()
    {
        var r = Reach(SyntheticFixture.Merge, LicenseGrade.A, SyntheticFixture.FreeOwnership);
        Assert.True(r.Reachable);
        Assert.DoesNotContain(SyntheticFixture.DlcSprint, r.ReachableEvents);
    }

    [Fact]
    public void Star_gate_insufficient_free_stars()
    {
        var r = Reach(SyntheticFixture.StarGate, LicenseGrade.A, SyntheticFixture.FreeOwnership);
        Assert.False(r.Reachable);
    }

    [Fact]
    public void Star_gate_reachable_with_dlc_star_shortcut()
    {
        var r = Reach(SyntheticFixture.StarGate, LicenseGrade.A, SyntheticFixture.DlcOwnership);
        Assert.True(r.Reachable);
        Assert.Contains(SyntheticFixture.DlcSprint, r.ReachableEvents);
    }

    [Fact]
    public void Dlc_sprint_not_reachable_without_dlc()
    {
        var r = Reach(SyntheticFixture.DlcSprint, LicenseGrade.A, SyntheticFixture.FreeOwnership);
        Assert.False(r.Reachable);
    }

    [Fact]
    public void Grade_too_low_limits_reachability()
    {
        var r = Reach(SyntheticFixture.Mid, LicenseGrade.R, SyntheticFixture.FreeOwnership);
        Assert.False(r.Reachable);
        Assert.Contains(SyntheticFixture.Rookie, r.ReachableEvents);
        Assert.DoesNotContain(SyntheticFixture.Mid, r.ReachableEvents);
    }
}
