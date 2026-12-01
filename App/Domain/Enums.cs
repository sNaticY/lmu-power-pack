namespace LMUPowerPack.Domain;

public enum EventType
{
    Single,
    Championship
}

/// <summary>Product license grade, ascending. R is lowest, A is highest.</summary>
public enum LicenseGrade
{
    R = 0,
    D = 1,
    C = 2,
    B = 3,
    A = 4
}

public static class LicenseGradeExtensions
{
    public static bool AtLeast(this LicenseGrade grade, LicenseGrade required) => grade >= required;
}

/// <summary>
/// Distinct projected lock reasons. Each maps to exactly one failed eligibility condition;
/// they are never merged, so the UI can show a separate reason for each separate failure.
/// </summary>
public enum LockReason
{
    Grade,
    Stars,
    Prerequisite,
    Dlc,
    Car,
    Track,
    Season,
    ContentLicense,
    /// <summary>
    /// The career's ownership has not been confirmed, so no entry can be granted and the five
    /// per-category ownership reasons are not guessed. Reported instead of Dlc/Car/Track/Season/
    /// ContentLicense when <see cref="CareerState.OwnershipConfirmed"/> is false.
    /// </summary>
    Unconfirmed
}

/// <summary>
/// Participation state, stored explicitly and orthogonal to result and eligibility.
/// Never inferred from eligibility. InProgress is reserved for the live flow (player clicked Drive).
/// </summary>
public enum ParticipationState
{
    NotEntered = 0,
    Entered = 1,
    InProgress = 2,
    Participated = 3
}

/// <summary>
/// Result state, stored explicitly and orthogonal to participation and eligibility.
/// Only Finished / Dnf are settled (locked, non-replayable). EditionCompleted /
/// EditionAbandoned are event-level results for championships.
/// </summary>
public enum ResultState
{
    None = 0,
    PendingVerification = 1,
    PendingAdjudication = 2,
    Finished = 3,
    Dnf = 4,
    EditionCompleted = 5,
    EditionAbandoned = 6
}
