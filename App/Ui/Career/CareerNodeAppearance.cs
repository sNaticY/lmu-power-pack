using LMUPowerPack.Domain;

namespace LMUPowerPack.App.Ui.Career;

public static class CareerNodeAppearance
{
    public static NodeAppearance For(CareerEventCardView card, bool? trackOwned = null, bool missingDlc = false,
        StageDefinition? round = null, bool? carAvailable = true)
    {
        var inProgress = round is null && card.IsEnrolled && !card.Rounds.IsDefaultOrEmpty
            || card.WeekendInProgress && (round is null || card.Detail?.Binding?.StageId == round.Id);
        if (inProgress) return new("is-in-progress", "◷", "IN PROGRESS");
        var claimed = round is null ? card.ClaimedStars : card.Goals
            .Where(g => g.Claimed && round.Goals.Any(r => r.Id == g.GoalId)).Sum(g => g.Stars);
        if (claimed > 0) return new("is-completed", "✓", "COMPLETED");
        if (missingDlc) return new("is-dlc-missing", "⊘", "DLC MISSING");
        if (trackOwned == false) return new("is-dlc-missing", "⊘", "TRACK UNAVAILABLE");
        if (carAvailable == false) return new("is-car-locked", "⊘", "CAR UNAVAILABLE");
        if (!card.MapRequirementsMet) return new("is-rules-locked", "▣", "CONDITIONS UNMET");
        if (trackOwned is null || carAvailable is null) return new("is-unconfirmed", "?", "OWNERSHIP UNCONFIRMED");
        return new("is-available", "▶", "AVAILABLE");
    }
}
