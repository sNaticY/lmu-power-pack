using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Domain;

public sealed record ReachabilityResult(bool Reachable, IReadOnlySet<EventId> ReachableEvents);

/// <summary>
/// Local reachability analysis over a set of event definitions. Given a fixed grade and ownership,
/// it computes which events can be legally reached by repeatedly entering events whose prerequisite
/// (any one starred), global-star threshold, grade and ownership are satisfied using only stars
/// claimable from events already in the reachable set. This is a rules projection, not a claim that
/// any specific player result has occurred; it never touches LMU.
/// </summary>
public static class Reachability
{
    public static ReachabilityResult Evaluate(
        EventId target,
        IReadOnlyCollection<EventDefinition> events,
        LicenseGrade careerGrade,
        Ownership owned)
    {
        var reachable = ComputeClosure(events, careerGrade, owned);
        return new ReachabilityResult(reachable.Contains(target), reachable);
    }

    /// <summary>
    /// Least-fixpoint optimistic closure: every event that can be entered assuming the player
    /// (a) holds <paramref name="careerGrade"/>, (b) owns <paramref name="owned"/>, and (c) claims
    /// every star from every reachable event. Order-independent: zero-prerequisite entry events are
    /// seeded by the same loop as everything else, so the result does not depend on event ordering.
    /// </summary>
    public static IReadOnlySet<EventId> ComputeClosure(
        IReadOnlyCollection<EventDefinition> events,
        LicenseGrade careerGrade,
        Ownership owned)
    {
        // First-wins on duplicate ids; duplicate content is a separate validator concern and must
        // not crash reachability.
        var byId = new Dictionary<EventId, EventDefinition>();
        foreach (var e in events)
            byId.TryAdd(e.Id, e);

        var reachable = new HashSet<EventId>();
        int poolStars = 0;

        bool changed;
        do
        {
            changed = false;
            foreach (var e in events)
            {
                if (reachable.Contains(e.Id)) continue;
                if (!careerGrade.AtLeast(e.RequiredGrade)) continue;
                if (!owned.Satisfies(e.Ownership)) continue;
                if (e.StarsRequired > poolStars) continue;
                if (e.Prerequisites.Count > 0 &&
                    !e.Prerequisites.Any(p =>
                        reachable.Contains(p) &&
                        byId.TryGetValue(p, out var prereq) &&
                        HasGoal(prereq)))
                    continue;

                reachable.Add(e.Id);
                poolStars += TotalStars(e);
                changed = true;
            }
        } while (changed);

        return reachable;
    }

    private static int TotalStars(EventDefinition e) => e.AllGoals.Sum(g => g.Stars);
    private static bool HasGoal(EventDefinition e) => e.AllGoals.Any();
}
