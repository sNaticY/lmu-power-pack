#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Domain;

/// <summary>
/// Read-only content config plus derived goal lookups. Separated from career state so content
/// updates never mutate already-claimed stars or in-progress attempts.
/// </summary>
public sealed class ContentCatalog
{
    private readonly IReadOnlyList<EventDefinition> _eventList;
    private readonly IReadOnlyDictionary<EventId, EventDefinition> _events;
    private readonly IReadOnlyDictionary<EventId, IReadOnlyList<StableGoalId>> _goalsByEvent;
    private readonly IReadOnlyDictionary<StableGoalId, int> _starsByGoal;
    private readonly IReadOnlyDictionary<StableGoalId, EventId> _eventByGoal;

    public ContentCatalog(IEnumerable<EventDefinition> events)
    {
        var list = events.ToList();
        _eventList = list;
        _events = list.ToDictionary(e => e.Id);

        var goalsByEvent = new Dictionary<EventId, List<StableGoalId>>();
        var starsByGoal = new Dictionary<StableGoalId, int>();
        var eventByGoal = new Dictionary<StableGoalId, EventId>();

        foreach (var e in list)
        {
            var goals = new List<StableGoalId>();
            foreach (var g in e.AllGoals)
            {
                if (!starsByGoal.TryAdd(g.Id, g.Stars))
                    throw new ArgumentException($"Duplicate StableGoalId across events: {g.Id.Value}");
                eventByGoal[g.Id] = e.Id;
                goals.Add(g.Id);
            }
            goalsByEvent[e.Id] = goals;
        }

        _goalsByEvent = goalsByEvent.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<StableGoalId>)kv.Value);
        _starsByGoal = starsByGoal;
        _eventByGoal = eventByGoal;
    }

    public IReadOnlyList<EventDefinition> Events => _eventList;

    public EventDefinition? TryGet(EventId id) => _events.TryGetValue(id, out var e) ? e : null;

    public IReadOnlyList<StableGoalId> Goals(EventDefinition ev) =>
        _goalsByEvent.TryGetValue(ev.Id, out var g) ? g : Array.Empty<StableGoalId>();

    public int TotalStars(EventDefinition ev) => Goals(ev).Sum(g => _starsByGoal[g]);

    /// <summary>Global star count = sum of star values of every claimed goal present in content.</summary>
    public int GlobalStars(IEnumerable<StableGoalId> claimed) =>
        claimed.Where(_starsByGoal.ContainsKey).Sum(g => _starsByGoal[g]);

    /// <summary>Events that own at least one claimed goal (i.e. have at least one star).</summary>
    public IReadOnlySet<EventId> StarredEvents(IEnumerable<StableGoalId> claimed)
    {
        var set = new HashSet<EventId>();
        foreach (var g in claimed)
            if (_eventByGoal.TryGetValue(g, out var ev))
                set.Add(ev);
        return set;
    }
}
