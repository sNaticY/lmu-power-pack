using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.Career;

public sealed record CloseAttemptIntent(CareerId CareerId, AttemptId AttemptId, string? RunId,
    string ConfirmationFingerprint);

public sealed record CloseAttemptPreview(string Reason, CloseAttemptIntent? Intent = null);
