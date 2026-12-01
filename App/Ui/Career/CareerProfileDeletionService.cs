using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

public sealed class CareerProfileDeletionService(OfficialCareerStore store, OfficialCareerCoordinator careers,
    LmuAutomationCoordinator coordinator, LmuRunStore runs, LmuEvidenceStore evidence)
{
    public async Task<string> DeleteAsync(CareerId id, CareerId selected, long revision, CancellationToken ct = default)
    {
        await careers.ConfigurationGate.WaitAsync(ct);
        try
        {
            return await coordinator.WithOperationLeaseAsync(token =>
                store.DeleteAsync(id, selected, revision, runs, evidence, token), ct);
        }
        finally { careers.ConfigurationGate.Release(); }
    }
}
