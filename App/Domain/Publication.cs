#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Domain;

/// <summary>A single structural or compatibility defect found while validating publishable content.</summary>
public sealed record ContentValidationError(string Code, string Message);

public sealed record ContentValidationResult(bool IsValid, IReadOnlyList<ContentValidationError> Errors)
{
    public static readonly ContentValidationResult Valid = new(true, Array.Empty<ContentValidationError>());
    public static ContentValidationResult Invalid(IEnumerable<ContentValidationError> errors) =>
        new(false, errors.ToArray());
}

/// <summary>
/// One published goal's stable identity and meaning. A goal whose event, star value, title or
/// executable predicate changes must be given a new <see cref="StableGoalId"/> so previously-claimed
/// stars are not reinterpreted. <see cref="Predicate"/> is omitted when absent so legacy manifests
/// keep their exact serialized shape.
/// </summary>
public sealed record GoalManifest(
    StableGoalId Id,
    EventId EventId,
    int Stars,
    string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalPredicate? Predicate = null);

/// <summary>
/// Published content manifest: the stable goal identities an update must preserve. Captured from a
/// prior released content set and compared against new content to forbid erasing or reinterpreting
/// already-claimable goals.
/// </summary>
public sealed record ContentManifest(IReadOnlyList<GoalManifest> Goals)
{
    public static ContentManifest Capture(IEnumerable<EventDefinition> events)
    {
        var goals = new List<GoalManifest>();
        foreach (var e in events)
            foreach (var g in e.AllGoals)
                goals.Add(new GoalManifest(g.Id, e.Id, g.Stars, g.Title, g.Predicate));
        return new ContentManifest(goals);
    }
}

/// <summary>
/// Publication-oriented content validator (structural). Rejects duplicate/blank/empty identifiers,
/// empty catalogs, missing entry events, dangling/self/cyclic prerequisites, star gates that cannot
/// be met even under an optimistic all-available closure, unsupported executable predicates, and
/// updates that would remove or change a previously-published goal id or predicate. It validates
/// the WHOLE catalog as structurally possible under
/// optimistic ownership (which may include DLC), and does NOT reject optional DLC branches; the
/// no-DLC terminal route is a separate, stricter concern handled by <see cref="ReleaseGate"/>. It
/// never invents a terminal/final event.
/// </summary>
public static class ContentValidator
{
    public static ContentValidationResult Validate(
        IReadOnlyList<EventDefinition> events,
        LicenseGrade optimisticGrade,
        Ownership optimisticOwned,
        ContentManifest? previous = null)
    {
        var list = events.ToList();
        var errors = new List<ContentValidationError>();

        if (list.Count == 0)
        {
            errors.Add(new ContentValidationError("EmptyCatalog", "No events are configured; the content catalog is empty."));
            return ContentValidationResult.Invalid(errors);
        }

        foreach (var e in list)
            if (string.IsNullOrWhiteSpace(e.Id.Value))
                errors.Add(new ContentValidationError("BlankEventId", "An event has a blank EventId."));

        foreach (var s in list.SelectMany(e => e.Stages))
            if (string.IsNullOrWhiteSpace(s.Id.Value))
                errors.Add(new ContentValidationError("BlankStageId", "A stage has a blank StageId."));

        foreach (var g in list.SelectMany(e => e.AllGoals))
            if (string.IsNullOrWhiteSpace(g.Id.Value))
                errors.Add(new ContentValidationError("BlankGoalId", "A goal has a blank StableGoalId."));

        // Legacy goals without a predicate remain valid (and remain non-settleable). Once content
        // opts into an executable predicate it must be a supported version/kind/scope/parameter set.
        foreach (var g in list.SelectMany(e => e.AllGoals))
            if (g.Predicate is { } predicate && !predicate.IsSupported)
                errors.Add(new ContentValidationError("UnsupportedGoalPredicate",
                    $"Goal '{g.Id.Value}' carries an unsupported predicate (version {predicate.Version}, kind {predicate.Kind}, scope {predicate.ClassScope}, class position {predicate.ClassPosition?.ToString() ?? "none"})."));

        foreach (var dup in list.GroupBy(e => e.Id).Where(g => g.Count() > 1))
            errors.Add(new ContentValidationError("DuplicateEventId", $"Duplicate EventId '{dup.Key.Value}'."));

        foreach (var dup in list.SelectMany(e => e.Stages).GroupBy(s => s.Id).Where(g => g.Count() > 1))
            errors.Add(new ContentValidationError("DuplicateStageId", $"Duplicate StageId '{dup.Key.Value}'."));

        foreach (var dup in list.SelectMany(e => e.AllGoals).GroupBy(g => g.Id).Where(g => g.Count() > 1))
            errors.Add(new ContentValidationError("DuplicateGoalId", $"Duplicate StableGoalId '{dup.Key.Value}'."));

        foreach (var e in list.Where(e => e.Stages.Count == 0))
            errors.Add(new ContentValidationError("EmptyStages", $"Event '{e.Id.Value}' has no stages."));

        var byId = new Dictionary<EventId, EventDefinition>();
        foreach (var e in list)
            byId.TryAdd(e.Id, e);

        foreach (var e in list)
        {
            foreach (var p in e.Prerequisites)
            {
                if (!byId.ContainsKey(p))
                    errors.Add(new ContentValidationError("DanglingPrerequisite", $"Event '{e.Id.Value}' references unknown prerequisite '{p.Value}'."));
                else if (p == e.Id)
                    errors.Add(new ContentValidationError("SelfPrerequisite", $"Event '{e.Id.Value}' lists itself as a prerequisite."));
            }
        }

        if (DetectCycle(list) is { } cycle)
            errors.Add(new ContentValidationError("PrerequisiteCycle", $"Prerequisite cycle: {string.Join(" -> ", cycle.Select(id => id.Value))}."));

        if (list.All(e => e.Prerequisites.Count != 0))
            errors.Add(new ContentValidationError("NoStartEvent", "No entry event (zero prerequisites) is configured; there is no start for a legal route."));

        // Unreachable required-star gate: with the optimistic closure (fixed grade + all-available
        // ownership, which may include DLC), flag any event whose global-star threshold exceeds the
        // maximum obtainable stars even when every branch is owned.
        var closure = Reachability.ComputeClosure(list, optimisticGrade, optimisticOwned);
        int maxStars = list.Where(e => closure.Contains(e.Id)).Sum(TotalStars);
        foreach (var e in list.Where(e => e.StarsRequired > maxStars))
            errors.Add(new ContentValidationError("UnreachableStars", $"Event '{e.Id.Value}' requires {e.StarsRequired} stars but at most {maxStars} are achievable under the optimistic closure."));

        if (previous is not null)
        {
            var currentGoals = new Dictionary<StableGoalId, GoalManifest>();
            foreach (var e in list)
                foreach (var g in e.AllGoals)
                    currentGoals[g.Id] = new GoalManifest(g.Id, e.Id, g.Stars, g.Title, g.Predicate);

            foreach (var prevGoal in previous.Goals)
            {
                if (!currentGoals.TryGetValue(prevGoal.Id, out var current))
                    errors.Add(new ContentValidationError("RemovedGoal", $"StableGoalId '{prevGoal.Id.Value}' was removed; previously-claimed stars would be erased."));
                else if (!Equals(current.Predicate, prevGoal.Predicate))
                    errors.Add(new ContentValidationError("ChangedGoalPredicate", $"StableGoalId '{prevGoal.Id.Value}' changed its executable predicate; it must be assigned a new id."));
                else if (current != prevGoal)
                    errors.Add(new ContentValidationError("ChangedGoal", $"StableGoalId '{prevGoal.Id.Value}' changed meaning (event/stars/title); it must be assigned a new id."));
            }
        }

        return errors.Count == 0 ? ContentValidationResult.Valid : ContentValidationResult.Invalid(errors);
    }

    /// <summary>True when the prerequisite graph contains a directed cycle (self-references excluded).</summary>
    public static bool HasPrerequisiteCycle(IReadOnlyList<EventDefinition> events) =>
        DetectCycle(events) is not null;

    private static int TotalStars(EventDefinition e) => e.AllGoals.Sum(g => g.Stars);

    private static IReadOnlyList<EventId>? DetectCycle(IReadOnlyList<EventDefinition> events)
    {
        var byId = events.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        var state = new Dictionary<EventId, int>(); // 0 unvisited, 1 visiting, 2 done
        var path = new List<EventId>();
        IReadOnlyList<EventId>? found = null;

        bool Dfs(EventId id)
        {
            if (!byId.ContainsKey(id)) return false;
            if (state.TryGetValue(id, out var s) && s == 2) return false;
            if (state.TryGetValue(id, out var visiting) && visiting == 1)
            {
                int start = path.IndexOf(id);
                found = path.Skip(start).Concat(new[] { id }).ToList();
                return true;
            }

            state[id] = 1;
            path.Add(id);
            foreach (var p in byId[id].Prerequisites)
            {
                if (p == id) continue; // self handled separately
                if (Dfs(p)) return true;
            }
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            return false;
        }

        foreach (var e in events)
            if (Dfs(e.Id)) return found;
        return null;
    }
}

public sealed record ReleaseGateIssue(string Code, string Message);

/// <summary>
/// Result of the release gate. <see cref="RouteExists"/> reports whether a legal optimistic free
/// route to the terminal exists. <see cref="CanPassRelease"/> is FAIL-CLOSED: it is always false
/// until a real, verifiable evidence source is wired in. <see cref="IsPreliminary"/> marks a valid
/// route whose assumptions (grade promotion, free-content obtainability) are still unproven.
/// </summary>
public sealed record ReleaseGateResult(
    bool RouteExists,
    bool CanPassRelease,
    bool IsPreliminary,
    IReadOnlyList<ReleaseGateIssue> Issues);

/// <summary>
/// Optimistic local release gate. This is a FAIL-CLOSED rule projection, NOT a full publish gate:
/// it only verifies that a no-DLC route from a start event to an explicitly configured terminal
/// exists under a fixed optimistic grade + free ownership. It does not — and cannot, without a real
/// evidence verifier — prove that grade promotion is achievable or that the free content is actually
/// obtainable in-game. Therefore <see cref="ReleaseGateResult.CanPassRelease"/> is always false and
/// a valid route is reported as <see cref="ReleaseGateResult.IsPreliminary"/> only. It never invents
/// a final event: a missing terminal fails the gate.
/// </summary>
public static class ReleaseGate
{
    public static ReleaseGateResult Evaluate(
        IReadOnlyList<EventDefinition> events,
        EventId? terminalEventId,
        LicenseGrade optimisticGrade,
        Ownership freeOwnership)
    {
        var list = events.ToList();
        var issues = new List<ReleaseGateIssue>();

        if (freeOwnership.Dlc.Count > 0)
        {
            issues.Add(new ReleaseGateIssue("DlcInFreeOwnership",
                "Free ownership must not include DLC; a no-DLC route cannot be validated against a DLC-containing baseline."));
            return Fail(issues);
        }

        if (terminalEventId is null)
        {
            issues.Add(new ReleaseGateIssue("MissingTerminalEvent",
                "No terminal event is configured; the release gate requires an explicit terminal EventId and will not invent one."));
            return Fail(issues);
        }

        if (list.All(e => e.Id != terminalEventId.Value))
        {
            issues.Add(new ReleaseGateIssue("TerminalEventNotFound",
                $"Configured terminal '{terminalEventId.Value.Value}' is not present in the content."));
            return Fail(issues);
        }

        if (list.All(e => e.Prerequisites.Count != 0))
        {
            issues.Add(new ReleaseGateIssue("NoStartEvent",
                "No entry event (zero prerequisites) is configured; there is no start for a legal route."));
            return Fail(issues);
        }

        if (ContentValidator.HasPrerequisiteCycle(list))
        {
            issues.Add(new ReleaseGateIssue("PrerequisiteCycle",
                "The prerequisite graph contains a cycle; the terminal cannot be legally reached."));
            return Fail(issues);
        }

        var closure = Reachability.ComputeClosure(list, optimisticGrade, freeOwnership);
        var terminal = list.First(e => e.Id == terminalEventId.Value);
        bool routeExists = closure.Contains(terminal.Id);

        if (!routeExists)
        {
            int maxStars = list.Where(e => closure.Contains(e.Id)).Sum(e => e.AllGoals.Sum(g => g.Stars));
            if (!freeOwnership.Satisfies(terminal.Ownership))
                issues.Add(new ReleaseGateIssue("DlcOnly",
                    $"Terminal '{terminal.Id.Value}' requires content not available without DLC (free ownership does not satisfy its requirements)."));
            else if (terminal.StarsRequired > maxStars)
                issues.Add(new ReleaseGateIssue("InsufficientStars",
                    $"Terminal '{terminal.Id.Value}' requires {terminal.StarsRequired} stars but only {maxStars} are obtainable on the free route."));
            else
                issues.Add(new ReleaseGateIssue("NoLegalRoute",
                    $"Terminal '{terminal.Id.Value}' is not reachable from a start event with the given grade and free ownership."));
            return Fail(issues);
        }

        // FAIL-CLOSED: a free route exists under the optimistic closure, but grade promotion and
        // free-content obtainability are unproven. No evidence verifier exists yet, so this is a
        // preliminary projection only — never a pass.
        issues.Add(new ReleaseGateIssue("Preliminary",
            "A free route exists under the optimistic grade/ownership closure, but grade promotion and free-content obtainability are not evidenced; the route is preliminary, not a verified release."));
        return new ReleaseGateResult(true, CanPassRelease: false, IsPreliminary: true, issues);
    }

    private static ReleaseGateResult Fail(List<ReleaseGateIssue> issues) =>
        new(false, false, false, issues);
}
