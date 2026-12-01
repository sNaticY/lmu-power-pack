using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class DraftRuleTests
{
    private static EventDefinition EventWithOwnership(
        OwnershipRequirements req,
        LicenseGrade grade = LicenseGrade.R,
        int starsRequired = 0,
        params EventId[] prerequisites) =>
        new(
            new EventId("ev"), "Event", EventType.Single, grade, starsRequired,
            prerequisites, req,
            new[] { new StageDefinition(new StageId("s1"), "s1", System.Array.Empty<GoalDefinition>()) },
            System.Array.Empty<GoalDefinition>());

    [Fact]
    public void CreateDraft_defaults_ownership_unconfirmed()
    {
        var draft = CareerState.CreateDraft(new CareerId("d1"), LicenseGrade.R);
        Assert.False(draft.OwnershipConfirmed);
    }

    [Fact]
    public void Create_defaults_ownership_confirmed()
    {
        var career = CareerState.Create(new CareerId("c1"), LicenseGrade.R);
        Assert.True(career.OwnershipConfirmed);
    }

    [Fact]
    public void Unknown_ownership_yields_single_unconfirmed_reason_not_missing_reasons()
    {
        var draft = CareerState.CreateDraft(new CareerId("d1"), LicenseGrade.R);
        var ev = EventWithOwnership(OwnershipRequirements.Of(
            dlc: new[] { "pack" }, cars: new[] { "car" }, tracks: new[] { "track" },
            seasons: new[] { "s" }, licenses: new[] { "l" }));

        var result = EligibilityEvaluator.Evaluate(ev, draft.Grade, 0, new HashSet<EventId>(), draft.Owned, draft.OwnershipConfirmed);

        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Unconfirmed, result.Reasons);
        Assert.DoesNotContain(LockReason.Dlc, result.Reasons);
        Assert.DoesNotContain(LockReason.Car, result.Reasons);
        Assert.DoesNotContain(LockReason.Track, result.Reasons);
        Assert.DoesNotContain(LockReason.Season, result.Reasons);
        Assert.DoesNotContain(LockReason.ContentLicense, result.Reasons);
        Assert.Single(result.Reasons);
    }

    [Fact]
    public void Unknown_ownership_still_reports_grade_and_stars()
    {
        var draft = CareerState.CreateDraft(new CareerId("d1"), LicenseGrade.R);
        var ev = EventWithOwnership(OwnershipRequirements.None, LicenseGrade.C, 5);

        var result = EligibilityEvaluator.Evaluate(ev, draft.Grade, 0, new HashSet<EventId>(), draft.Owned, draft.OwnershipConfirmed);

        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Grade, result.Reasons);
        Assert.Contains(LockReason.Stars, result.Reasons);
        Assert.Contains(LockReason.Unconfirmed, result.Reasons);
    }

    [Fact]
    public void Confirmed_ownership_still_yields_distinct_missing_reasons()
    {
        var career = CareerState.Create(new CareerId("c1"), LicenseGrade.R);
        var ev = EventWithOwnership(OwnershipRequirements.Of(dlc: new[] { "pack" }, cars: new[] { "car" }));

        var result = EligibilityEvaluator.Evaluate(ev, career.Grade, 0, new HashSet<EventId>(), career.Owned, career.OwnershipConfirmed);

        Assert.False(result.IsEligible);
        Assert.Contains(LockReason.Dlc, result.Reasons);
        Assert.Contains(LockReason.Car, result.Reasons);
        Assert.DoesNotContain(LockReason.Unconfirmed, result.Reasons);
    }

    [Fact]
    public void Projection_reports_unconfirmed_lock_for_draft()
    {
        var draft = CareerState.CreateDraft(new CareerId("d1"), LicenseGrade.A, SyntheticFixture.FreeOwnership);
        var catalog = SyntheticFixture.BuildCatalog();

        var node = MapProjection.Project(catalog, draft).Single(n => n.Event.Id == SyntheticFixture.Rookie);

        Assert.False(node.IsEnterable);
        Assert.Contains(LockReason.Unconfirmed, node.LockReasons);
    }

    [Fact]
    public void AttemptGate_refuses_draft_unknown_ownership()
    {
        var draft = CareerState.CreateDraft(new CareerId("d1"), LicenseGrade.A, SyntheticFixture.FreeOwnership);
        var catalog = SyntheticFixture.BuildCatalog();
        var rookie = catalog.TryGet(SyntheticFixture.Rookie)!;

        var result = AttemptGate.TryEnter(draft, rookie, catalog);

        var locked = Assert.IsType<AttemptEntryResult.Locked>(result);
        Assert.Contains(LockReason.Unconfirmed, locked.Reasons);
    }

    // --- App-global cross-slot entry gate ---

    private static CareerState Slot(string id, LicenseGrade grade = LicenseGrade.A) =>
        CareerState.Create(new CareerId(id), grade, SyntheticFixture.FreeOwnership);

    private static (ContentCatalog Catalog, EventDefinition Rookie) Fixture()
    {
        var catalog = SyntheticFixture.BuildCatalog();
        return (catalog, catalog.TryGet(SyntheticFixture.Rookie)!);
    }

    private static CareerState EnteredSlot(string id)
    {
        var (catalog, rookie) = Fixture();
        return Assert.IsType<AttemptEntryResult.Entered>(
            AttemptGate.TryEnter(Slot(id), rookie, catalog)).Career;
    }

    [Fact]
    public void Cross_slot_busy_when_another_slot_holds_active_attempt()
    {
        var (catalog, rookie) = Fixture();
        var busyOther = EnteredSlot("b");
        var target = Slot("a");

        var result = AttemptGate.TryEnterAcrossCareers(target, new[] { target, busyOther }, rookie, catalog);

        var busy = Assert.IsType<CrossSlotEntryResult.Busy>(result);
        Assert.Equal(new CareerId("b"), busy.OwnerCareerId);
        Assert.NotNull(busy.Existing);
        Assert.Equal(SyntheticFixture.Rookie, busy.Existing.EventId);
    }

    [Fact]
    public void Cross_slot_busy_when_target_itself_holds_active_attempt()
    {
        var (catalog, rookie) = Fixture();
        var target = EnteredSlot("a");

        var result = AttemptGate.TryEnterAcrossCareers(target, new[] { target }, rookie, catalog);

        var busy = Assert.IsType<CrossSlotEntryResult.Busy>(result);
        Assert.Equal(new CareerId("a"), busy.OwnerCareerId);
    }

    [Fact]
    public void Cross_slot_invalid_when_collection_empty()
    {
        var (catalog, rookie) = Fixture();
        var result = AttemptGate.TryEnterAcrossCareers(Slot("a"), System.Array.Empty<CareerState>(), rookie, catalog);
        Assert.IsType<CrossSlotEntryResult.Invalid>(result);
    }

    [Fact]
    public void Cross_slot_invalid_when_target_not_in_collection()
    {
        var (catalog, rookie) = Fixture();
        var result = AttemptGate.TryEnterAcrossCareers(Slot("a"), new[] { Slot("b") }, rookie, catalog);
        var invalid = Assert.IsType<CrossSlotEntryResult.Invalid>(result);
        Assert.Contains("a", invalid.Reason);
    }

    [Fact]
    public void Cross_slot_invalid_when_target_appears_more_than_once()
    {
        var (catalog, rookie) = Fixture();
        var result = AttemptGate.TryEnterAcrossCareers(Slot("a"), new[] { Slot("a"), Slot("a") }, rookie, catalog);
        Assert.IsType<CrossSlotEntryResult.Invalid>(result);
    }

    [Fact]
    public void Cross_slot_eligible_path_enters_target()
    {
        var (catalog, rookie) = Fixture();
        var target = Slot("a");
        var other = Slot("b");

        var result = AttemptGate.TryEnterAcrossCareers(target, new[] { target, other }, rookie, catalog);

        var entered = Assert.IsType<CrossSlotEntryResult.Entered>(result);
        Assert.Equal(new CareerId("a"), entered.Career.Id);
        Assert.NotNull(entered.Attempt);
        Assert.Equal(SyntheticFixture.Rookie, entered.Attempt.EventId);
        Assert.Equal(ParticipationState.Entered, entered.Career.Participation[SyntheticFixture.Rookie]);
        Assert.Null(other.ActiveAttempt);
    }

    [Fact]
    public void Cross_slot_unknown_ownership_remains_blocked()
    {
        var (catalog, rookie) = Fixture();
        var draft = CareerState.CreateDraft(new CareerId("a"), LicenseGrade.A, SyntheticFixture.FreeOwnership);

        var result = AttemptGate.TryEnterAcrossCareers(draft, new[] { draft }, rookie, catalog);

        var locked = Assert.IsType<CrossSlotEntryResult.Locked>(result);
        Assert.Contains(LockReason.Unconfirmed, locked.Reasons);
    }
}
