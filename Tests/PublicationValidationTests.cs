using System;
using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class PublicationValidationTests
{
    private static readonly OwnershipRequirements Free = OwnershipRequirements.Of(
        cars: new[] { "gt3-base" }, tracks: new[] { "sebring" }, seasons: new[] { "base" }, licenses: new[] { "gt3" });

    private static readonly Ownership FreeOwned = Ownership.Of(
        cars: new[] { "gt3-base" }, tracks: new[] { "sebring" }, seasons: new[] { "base" }, licenses: new[] { "gt3" });

    // Optimistic all-available ownership: everything owned, including DLC. Used by the structural
    // validator, which checks the whole catalog is possible and does NOT reject optional DLC branches.
    private static readonly Ownership AllOwned = Ownership.Of(
        dlc: new[] { "pack" }, cars: new[] { "gt3-base" }, tracks: new[] { "sebring" }, seasons: new[] { "base" }, licenses: new[] { "gt3" });

    private static readonly OwnershipRequirements DlcReq = OwnershipRequirements.Of(
        dlc: new[] { "pack" }, cars: new[] { "gt3-base" }, tracks: new[] { "sebring" }, seasons: new[] { "base" }, licenses: new[] { "gt3" });

    private static EventDefinition Single(
        string id,
        int starsRequired = 0,
        string[]? prereqs = null,
        int starReward = 1,
        OwnershipRequirements? ownership = null,
        string? stageId = null,
        string? goalId = null)
    {
        var goal = goalId ?? id + "-win";
        return new EventDefinition(
            new EventId(id), id, EventType.Single, LicenseGrade.A, starsRequired,
            (prereqs ?? Array.Empty<string>()).Select(p => new EventId(p)).ToArray(),
            ownership ?? Free,
            new[] { new StageDefinition(new StageId(stageId ?? id + "-s1"), "stage", new[] { new GoalDefinition(new StableGoalId(goal), goal, starReward) }) },
            Array.Empty<GoalDefinition>());
    }

    private static IReadOnlyList<EventDefinition> FreeChain() => new[]
    {
        Single("start"),
        Single("mid", 1, new[] { "start" }),
        Single("terminal", 2, new[] { "mid" })
    };

    // --- ContentValidator structural ---

    [Fact]
    public void Validator_accepts_well_formed_chain()
    {
        var result = ContentValidator.Validate(FreeChain(), LicenseGrade.A, FreeOwned);
        Assert.True(result.IsValid);
    }

    [Fact]
    public void Validator_rejects_empty_catalog()
    {
        var result = ContentValidator.Validate(Array.Empty<EventDefinition>(), LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "EmptyCatalog");
    }

    [Fact]
    public void Validator_accepts_dlc_branch_under_full_ownership()
    {
        // An optional DLC branch with its own DLC-only prereq and star threshold: structurally possible
        // when everything is owned (start 1 + mid 1 + dlc-branch 1 = 3 stars -> dlc-terminal), so the
        // structural validator must NOT flag unreachable stars and must NOT reject DLC ownership.
        var events = new[]
        {
            Single("start"),
            Single("mid", 1, new[] { "start" }),
            Single("dlc-branch", 1, new[] { "start" }, ownership: DlcReq),
            Single("dlc-terminal", 3, new[] { "dlc-branch" }, ownership: DlcReq)
        };
        var result = ContentValidator.Validate(events, LicenseGrade.A, AllOwned);
        Assert.True(result.IsValid);
    }

    [Fact]
    public void Validator_rejects_truly_impossible_star_threshold_even_with_full_ownership()
    {
        // Even with DLC fully owned, start + dlc yield only 2 stars, so a 5-star gate is impossible.
        var events = new[]
        {
            Single("start"),
            Single("dlc", 1, new[] { "start" }, ownership: DlcReq),
            Single("terminal", 5, new[] { "dlc" })
        };
        var result = ContentValidator.Validate(events, LicenseGrade.A, AllOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "UnreachableStars");
    }

    [Fact]
    public void Validator_rejects_no_start_event()
    {
        var events = new[] { Single("a", prereqs: new[] { "b" }), Single("b", prereqs: new[] { "a" }) };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "NoStartEvent");
    }

    [Fact]
    public void Validator_rejects_blank_event_id()
    {
        var events = new[] { Single("") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "BlankEventId");
    }

    [Fact]
    public void Validator_rejects_blank_stage_id()
    {
        var events = new[] { Single("a", stageId: "") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "BlankStageId");
    }

    [Fact]
    public void Validator_rejects_blank_goal_id()
    {
        var events = new[] { Single("a", goalId: "") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "BlankGoalId");
    }

    [Fact]
    public void Validator_rejects_duplicate_event_id()
    {
        var events = new[] { Single("a"), Single("a", stageId: "a-other") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "DuplicateEventId");
    }

    [Fact]
    public void Validator_rejects_duplicate_stage_id()
    {
        var events = new[] { Single("a", stageId: "shared"), Single("b", stageId: "shared") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "DuplicateStageId");
    }

    [Fact]
    public void Validator_rejects_duplicate_goal_id()
    {
        var events = new[] { Single("a"), Single("b", goalId: "a-win") };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "DuplicateGoalId");
    }

    [Fact]
    public void Validator_rejects_empty_stages()
    {
        var empty = new EventDefinition(
            new EventId("e"), "e", EventType.Single, LicenseGrade.A, 0,
            Array.Empty<EventId>(), Free, Array.Empty<StageDefinition>(), Array.Empty<GoalDefinition>());
        var result = ContentValidator.Validate(new[] { empty }, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "EmptyStages");
    }

    [Fact]
    public void Validator_rejects_dangling_prerequisite()
    {
        var events = new[] { Single("a", prereqs: new[] { "ghost" }) };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "DanglingPrerequisite");
    }

    [Fact]
    public void Validator_rejects_self_prerequisite()
    {
        var events = new[] { Single("a", prereqs: new[] { "a" }) };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "SelfPrerequisite");
    }

    [Fact]
    public void Validator_rejects_prerequisite_cycle()
    {
        var events = new[] { Single("a", prereqs: new[] { "b" }), Single("b", prereqs: new[] { "a" }) };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "PrerequisiteCycle");
    }

    [Fact]
    public void Validator_rejects_unreachable_star_gate()
    {
        var events = new[] { Single("a", starsRequired: 5) };
        var result = ContentValidator.Validate(events, LicenseGrade.A, FreeOwned);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "UnreachableStars");
    }

    // --- ContentValidator compatibility with previous manifest ---

    [Fact]
    public void Validator_rejects_removed_goal()
    {
        var previous = ContentManifest.Capture(FreeChain());
        var current = FreeChain().Where(e => e.Id.Value != "terminal").ToList();
        var result = ContentValidator.Validate(current, LicenseGrade.A, FreeOwned, previous);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "RemovedGoal");
    }

    [Fact]
    public void Validator_rejects_changed_goal()
    {
        var previous = ContentManifest.Capture(FreeChain());
        var current = new[]
        {
            Single("start", starReward: 5),
            Single("mid", 1, new[] { "start" }),
            Single("terminal", 2, new[] { "mid" })
        };
        var result = ContentValidator.Validate(current, LicenseGrade.A, FreeOwned, previous);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "ChangedGoal");
    }

    // --- ReleaseGate ---

    [Fact]
    public void Gate_fails_when_terminal_not_configured()
    {
        var result = ReleaseGate.Evaluate(FreeChain(), null, LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.False(result.CanPassRelease);
        Assert.False(result.IsPreliminary);
        Assert.Contains(result.Issues, i => i.Code == "MissingTerminalEvent");
    }

    [Fact]
    public void Gate_fails_when_terminal_not_in_content()
    {
        var result = ReleaseGate.Evaluate(FreeChain(), new EventId("nope"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "TerminalEventNotFound");
    }

    [Fact]
    public void Gate_rejects_dlc_in_free_ownership()
    {
        var result = ReleaseGate.Evaluate(FreeChain(), new EventId("terminal"), LicenseGrade.A, AllOwned);
        Assert.False(result.RouteExists);
        Assert.False(result.CanPassRelease);
        Assert.Contains(result.Issues, i => i.Code == "DlcInFreeOwnership");
    }

    [Fact]
    public void Gate_free_route_still_checks_only_free_for_dlc_branch()
    {
        // Structurally possible under full ownership (see Validator_accepts_dlc_branch_under_full_ownership),
        // but the release gate uses a strict no-DLC baseline, so the DLC-only terminal is unreachable on
        // the free route and reported as DlcOnly — the optional DLC branch does not create a free route.
        var events = new[]
        {
            Single("start"),
            Single("mid", 1, new[] { "start" }),
            Single("dlc-branch", 1, new[] { "start" }, ownership: DlcReq),
            Single("dlc-terminal", 3, new[] { "dlc-branch" }, ownership: DlcReq)
        };
        var result = ReleaseGate.Evaluate(events, new EventId("dlc-terminal"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "DlcOnly");
    }

    [Fact]
    public void Gate_marks_free_route_preliminary_and_fail_closed()
    {
        var result = ReleaseGate.Evaluate(FreeChain(), new EventId("terminal"), LicenseGrade.A, FreeOwned);
        Assert.True(result.RouteExists);
        Assert.True(result.IsPreliminary);
        // FAIL-CLOSED: no evidence verifier exists, so a valid route can never pass release.
        Assert.False(result.CanPassRelease);
    }

    [Fact]
    public void Gate_fails_when_no_start_event()
    {
        // Every event references a prerequisite, so there is no entry point.
        var events = new[] { Single("a", prereqs: new[] { "ghost" }) };
        var result = ReleaseGate.Evaluate(events, new EventId("a"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "NoStartEvent");
    }

    [Fact]
    public void Gate_fails_on_cycle()
    {
        var events = new[]
        {
            Single("start"),
            Single("a", prereqs: new[] { "b" }),
            Single("b", prereqs: new[] { "a" }),
            Single("terminal", 2, new[] { "a" })
        };
        var result = ReleaseGate.Evaluate(events, new EventId("terminal"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "PrerequisiteCycle");
    }

    [Fact]
    public void Gate_fails_insufficient_stars()
    {
        var events = new[]
        {
            Single("start"),
            Single("terminal", 5, new[] { "start" })
        };
        var result = ReleaseGate.Evaluate(events, new EventId("terminal"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "InsufficientStars");
    }

    [Fact]
    public void Gate_fails_dlc_only_terminal()
    {
        var events = new[]
        {
            Single("start"),
            Single("terminal", 1, new[] { "start" }, ownership: DlcReq)
        };
        var result = ReleaseGate.Evaluate(events, new EventId("terminal"), LicenseGrade.A, FreeOwned);
        Assert.False(result.RouteExists);
        Assert.Contains(result.Issues, i => i.Code == "DlcOnly");
    }

    [Fact]
    public void Gate_optional_dlc_branch_does_not_block_free_target()
    {
        var events = new[]
        {
            Single("start"),
            Single("mid", 1, new[] { "start" }),
            Single("dlc-branch", 1, new[] { "start" }, ownership: DlcReq),
            Single("terminal", 2, new[] { "mid", "dlc-branch" })
        };
        var result = ReleaseGate.Evaluate(events, new EventId("terminal"), LicenseGrade.A, FreeOwned);
        Assert.True(result.RouteExists);
        Assert.True(result.IsPreliminary);
        Assert.False(result.CanPassRelease);
    }
}
