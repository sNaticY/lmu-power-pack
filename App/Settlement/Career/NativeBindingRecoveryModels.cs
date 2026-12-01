using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.Career;

public sealed record NativeBindingRecoveryIntent(CareerId CareerId, AttemptId AttemptId, string RunId,
    long ExpectedRevision, long NativeSessionId, string ConfirmationFingerprint);

public sealed record NativeBindingRecoveryPreview(string Reason, string Source,
    NativeBindingRecoveryIntent? Intent = null);

public sealed record NativeBindingRecoveryResult(bool Replayed, long NativeSessionId);
