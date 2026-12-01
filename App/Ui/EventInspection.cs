#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Domain;

namespace LMUPowerPack.App.Ui;

/// <summary>One inspectable square: overall-only goals or one round's own facts and goals.</summary>
public sealed record EventInspection(MapNode Node, StageNode? Stage, IReadOnlyList<GoalDefinition> Goals, int ClaimedGoals)
{
    public bool IsOverall => Stage is null && Node.Event.Type == EventType.Championship;
    public string Title => Stage?.Stage.Title ?? Node.Event.Title;
    public string Key => $"{Node.Event.Id.Value}:{Stage?.Stage.Id.Value ?? "overall"}";
    public StageRaceInfo? RaceInfo => Stage is not null ? Stage.Stage.RaceInfo
        : IsOverall ? null : Node.Event.Stages.FirstOrDefault()?.RaceInfo;
    public string Venue => IsOverall
        ? string.Join(" · ", Node.Event.Stages.Select(stage => stage.RaceInfo?.Venue ?? "Venue not configured"))
        : RaceInfo?.Venue ?? "Venue not configured";
    public string Format => IsOverall ? "Championship overall" : RaceInfo?.Format ?? "Race";
    public ParticipationState Participation => Stage?.Participation ?? Node.Participation;
    public ResultState Result => Stage?.Result ?? Node.Result;
    public int ClaimedStars(CareerState career) => Goals.Where(goal => career.ClaimedGoals.Contains(goal.Id)).Sum(goal => goal.Stars);
    public int TotalStars => Goals.Sum(goal => goal.Stars);

    public static EventInspection Create(MapNode node, ContentCatalog catalog, CareerState career, StageId? stageId = null)
    {
        StageNode? stage = null;
        if (stageId is { } id)
        {
            if (node.Event.Type != EventType.Championship) throw new ArgumentException("Only championships have selectable rounds.", nameof(stageId));
            stage = MapProjection.ProjectStages(catalog, career, node.Event).FirstOrDefault(s => s.Stage.Id == id)
                ?? throw new ArgumentException("The round does not belong to this championship.", nameof(stageId));
        }
        var goals = stage?.Stage.Goals ?? (node.Event.Type == EventType.Championship ? node.Event.OverallGoals : node.Event.AllGoals.ToArray());
        return new(node, stage, goals, goals.Count(goal => career.ClaimedGoals.Contains(goal.Id)));
    }

    public NodeAppearance Appearance => Stage is null ? NodeAppearance.For(Node) : NodeAppearance.For(Node with
    {
        Participation = Stage.Participation,
        Result = Stage.Result,
        // Only the active round is ready; other unfinished rounds remain sequentially locked.
        IsEnterable = Node.IsEnterable && Stage.IsCurrent,
        LockReasons = Node.LockReasons.Count > 0 || Stage.IsCurrent || Stage.IsSettled
            ? Node.LockReasons : new[] { LockReason.Prerequisite }
    });
}
