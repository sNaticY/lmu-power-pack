using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class OwnershipTests
{
    private static readonly StableGoalId G = new("g");

    private static EventDefinition Event(OwnershipRequirements req) =>
        new(new EventId("ev"), "Event", EventType.Single, LicenseGrade.R, 0,
            System.Array.Empty<EventId>(), req,
            new[] { new StageDefinition(new StageId("s1"), "s1", new[] { new GoalDefinition(G, "g") }) },
            System.Array.Empty<GoalDefinition>());

    private static EligibilityResult Evaluate(EventDefinition ev, Ownership owned) =>
        EligibilityEvaluator.Evaluate(ev, LicenseGrade.R, 0, new HashSet<EventId>(), owned);

    [Fact]
    public void Missing_dlc_is_locked()
    {
        var ev = Event(OwnershipRequirements.Of(dlc: new[] { "2024-pack-2" }));
        var owned = Ownership.Of(dlc: new[] { "2024-pack-1" });
        var r = Evaluate(ev, owned);
        Assert.False(r.IsEligible);
        Assert.Contains(LockReason.Dlc, r.Reasons);
    }

    [Fact]
    public void Missing_car_is_locked()
    {
        var ev = Event(OwnershipRequirements.Of(cars: new[] { "gt3-luxury" }));
        var owned = Ownership.Of(cars: new[] { "gt3-base" });
        var r = Evaluate(ev, owned);
        Assert.False(r.IsEligible);
        Assert.Contains(LockReason.Car, r.Reasons);
    }

    [Fact]
    public void Missing_track_is_locked()
    {
        var ev = Event(OwnershipRequirements.Of(tracks: new[] { "silverstone" }));
        var owned = Ownership.Of(tracks: new[] { "sebring" });
        var r = Evaluate(ev, owned);
        Assert.False(r.IsEligible);
        Assert.Contains(LockReason.Track, r.Reasons);
    }

    [Fact]
    public void Missing_season_is_locked()
    {
        var ev = Event(OwnershipRequirements.Of(seasons: new[] { "2025" }));
        var owned = Ownership.Of(seasons: new[] { "base" });
        var r = Evaluate(ev, owned);
        Assert.False(r.IsEligible);
        Assert.Contains(LockReason.Season, r.Reasons);
    }

    [Fact]
    public void Missing_content_license_is_locked()
    {
        var ev = Event(OwnershipRequirements.Of(licenses: new[] { "hypercar" }));
        var owned = Ownership.Of(licenses: new[] { "gt3" });
        var r = Evaluate(ev, owned);
        Assert.False(r.IsEligible);
        Assert.Contains(LockReason.ContentLicense, r.Reasons);
    }

    [Fact]
    public void All_owned_no_ownership_lock()
    {
        var ev = Event(OwnershipRequirements.Of(
            dlc: new[] { "2024-pack-1" },
            cars: new[] { "gt3-base" },
            tracks: new[] { "imola" },
            seasons: new[] { "2024" },
            licenses: new[] { "gt3" }));
        var owned = Ownership.Of(
            dlc: new[] { "2024-pack-1" },
            cars: new[] { "gt3-base" },
            tracks: new[] { "imola" },
            seasons: new[] { "2024" },
            licenses: new[] { "gt3" });
        var r = Evaluate(ev, owned);
        Assert.True(r.IsEligible);
        Assert.Empty(r.Reasons);
    }

    [Fact]
    public void Multiple_missing_categories_are_distinct()
    {
        var ev = Event(OwnershipRequirements.Of(
            dlc: new[] { "pack-x" },
            cars: new[] { "car-x" },
            tracks: new[] { "track-x" }));
        var r = Evaluate(ev, Ownership.Empty);
        Assert.Contains(LockReason.Dlc, r.Reasons);
        Assert.Contains(LockReason.Car, r.Reasons);
        Assert.Contains(LockReason.Track, r.Reasons);
        Assert.Equal(r.Reasons.Count, r.Reasons.Distinct().Count());
    }
}
