using System.Collections.Immutable;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Tests.Support;

/// <summary>In-memory visual fixture only. Never saved as the player's career progress.</summary>
public static class OfflineMapPreview
{
    public static EventId InitialSelection => SyntheticFixture.Advanced;

    public static CareerState Create() => CareerState.Create(
        new CareerId("ui-preview-only"), LicenseGrade.C, SyntheticFixture.FreeOwnership) with
    {
        ClaimedGoals = ImmutableHashSet.Create(SyntheticFixture.RookieWin, SyntheticFixture.MidWin),
        Participation = ImmutableDictionary<EventId, ParticipationState>.Empty
            .Add(SyntheticFixture.Rookie, ParticipationState.Participated)
            .Add(SyntheticFixture.Mid, ParticipationState.Participated),
        Results = ImmutableDictionary<EventId, ResultState>.Empty
            .Add(SyntheticFixture.Rookie, ResultState.Finished)
            .Add(SyntheticFixture.Mid, ResultState.Finished),
        Stages = ImmutableDictionary<StageId, StageRecord>.Empty
            .Add(new StageId("rookie-s1"), new(ParticipationState.Participated, ResultState.Finished))
            .Add(new StageId("mid-s1"), new(ParticipationState.Participated, ResultState.Finished))
    };
}
