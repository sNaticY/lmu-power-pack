using System;
using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Domain;

public sealed record EligibilityResult(bool IsEligible, IReadOnlyList<LockReason> Reasons)
{
    public static readonly EligibilityResult Eligible = new(true, Array.Empty<LockReason>());
}

/// <summary>
/// Single source of entry eligibility: the same evaluator is used by the attempt gate
/// (can I actually enter?) and by the UI projection (why is this node locked?).
/// Conditions are ANDed; only the prerequisite group is an OR of "any one starred event".
/// Lock reasons are reported distinctly, one per failed condition, never merged.
/// </summary>
public static class EligibilityEvaluator
{
    public static EligibilityResult Evaluate(
        EventDefinition ev,
        LicenseGrade careerGrade,
        int careerGlobalStars,
        IReadOnlySet<EventId> starredEvents,
        Ownership owned,
        bool ownershipConfirmed = true)
    {
        var reasons = new List<LockReason>();

        if (careerGrade < ev.RequiredGrade)
            reasons.Add(LockReason.Grade);

        if (careerGlobalStars < ev.StarsRequired)
            reasons.Add(LockReason.Stars);

        if (ev.Prerequisites.Count > 0 && !ev.Prerequisites.Any(starredEvents.Contains))
            reasons.Add(LockReason.Prerequisite);

        if (!ownershipConfirmed)
        {
            // Ownership unknown: a single "unconfirmed" reason, never the five guessed gaps.
            reasons.Add(LockReason.Unconfirmed);
        }
        else
        {
            if (!owned.Dlc.IsSupersetOf(ev.Ownership.Dlc))
                reasons.Add(LockReason.Dlc);
            if (!owned.Cars.IsSupersetOf(ev.Ownership.Cars))
                reasons.Add(LockReason.Car);
            if (!owned.Tracks.IsSupersetOf(ev.Ownership.Tracks))
                reasons.Add(LockReason.Track);
            if (!owned.Seasons.IsSupersetOf(ev.Ownership.Seasons))
                reasons.Add(LockReason.Season);
            if (!owned.ContentLicenses.IsSupersetOf(ev.Ownership.ContentLicenses))
                reasons.Add(LockReason.ContentLicense);
        }

        return new EligibilityResult(reasons.Count == 0, reasons);
    }
}
