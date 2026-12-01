using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    public Task<NativeBindingRecoveryPreview> PreviewNativeBindingRecoveryAsync(CareerId careerId,
        AttemptId attemptId, CancellationToken ct = default) =>
        _runs.PreviewNativeBindingRecoveryAsync(careerId, attemptId, ct);

    public async Task<CareerOperationResult> RecoverNativeBindingAsync(Guid requestId,
        NativeBindingRecoveryIntent intent, CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await _runs.RecoverNativeBindingAsync(requestId, intent, ct).ConfigureAwait(false);
            return new(result.Replayed ? CareerOperationStatus.Replayed : CareerOperationStatus.Succeeded,
                $"Native weekend identity {result.NativeSessionId} recovered from this attempt's retained copies. No results or rewards were changed.",
                requestId, intent.CareerId, intent.AttemptId, null, await LoadAsync(intent.CareerId, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OfficialPersistenceException or LmuAutomationPreAdmissionException)
        {
            return await BlockedAsync(ex.Message, requestId, intent.CareerId, intent.AttemptId, null, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }
}
