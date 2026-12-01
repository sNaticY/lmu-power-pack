#nullable enable
namespace LMUPowerPack.App.Ui.Career;

/// <summary>
/// Pure shared gate for existing weekend actions. It keeps the observable difference where an
/// active dispatch may still be managed while its observation is running.
/// </summary>
public readonly record struct CareerWeekendPermissions(
    bool SessionUiBusy,
    bool ResumeUiBusy,
    bool CanManageExistingAttempt)
{
    // Background result observation is busy, but switching may still open the existing-attempt confirmation.
    public bool CanSwitchWeekend => SessionUiBusy && CanManageExistingAttempt;

    public static CareerWeekendPermissions Evaluate(
        bool enrollmentBusy,
        bool careerSessionBusy,
        string careerSessionOperation,
        bool officialSessionBusy,
        bool practiceBusy,
        bool practiceServiceBusy,
        bool placementBusy,
        bool gt3Saving,
        bool nativeRecoveryChecking,
        bool closingAttempt,
        bool watchingWeekend,
        bool hasActiveCareer,
        bool isEnrolledSeriesWithoutBinding)
    {
        var sessionUiBusy = enrollmentBusy || careerSessionBusy || officialSessionBusy
            || practiceBusy || practiceServiceBusy || placementBusy || gt3Saving
            || nativeRecoveryChecking || closingAttempt;

        var resumeUiBusy = (sessionUiBusy && !watchingWeekend) || officialSessionBusy
            || practiceBusy || practiceServiceBusy || placementBusy
            || nativeRecoveryChecking || closingAttempt;

        var careerWorkIsObservation = !careerSessionBusy
            || careerSessionOperation.StartsWith("dispatch:", StringComparison.Ordinal);
        var canManageExistingAttempt = hasActiveCareer && !isEnrolledSeriesWithoutBinding
            && !enrollmentBusy && !officialSessionBusy && !practiceBusy && !practiceServiceBusy
            && !placementBusy && !gt3Saving && !nativeRecoveryChecking && !closingAttempt
            && careerWorkIsObservation;

        return new(sessionUiBusy, resumeUiBusy, canManageExistingAttempt);
    }
}
