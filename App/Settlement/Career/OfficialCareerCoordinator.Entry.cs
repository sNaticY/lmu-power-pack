using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    public Task ConfirmManualAiAsync(CareerId id, string name, int ai, CancellationToken ct = default) =>
        CompleteEntryAsync(id, new CareerEntry(name.Trim(), ai, "Manual"), ct);

    internal Task ConfirmPlacementAsync(CareerId id, int ai, string version, double lap, CancellationToken ct) =>
        CompleteEntryAsync(id, new CareerEntry("", ai, "Placement", version, lap), ct);

    public async Task SetAiAdjustmentAsync(CareerId id, int adjustment, long expectedRevision,
        CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _careers.MutateAsync(id, expectedRevision, (current, _) =>
            {
                if (current.Entry is not { IsRated: true } entry)
                    throw new OfficialPersistenceException(OfficialPersistenceError.InvalidInput,
                        "Confirm initial AI before adjusting difficulty.");
                var updated = entry with { AiAdjustment = adjustment };
                updated.Validate();
                if (updated == entry) return (current, false);
                // Existing executions and saves retain their frozen setup; this is a preference
                // for future starts, never a rewrite of an active run or settled history.
                return (current with { Entry = updated, Revision = checked(current.Revision + 1) }, true);
            }, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }

    private async Task CompleteEntryAsync(CareerId id, CareerEntry proposed, CancellationToken ct)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _careers.MutateAsync(id, null, (current, _) =>
            {
                var entry = proposed with { Name = current.Entry?.Name ?? proposed.Name };
                entry.Validate();
                if (current.Entry?.IsRated == true)
                {
                    if (current.Entry == entry) return (current, false);
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict, "Initial AI is already locked for this career.");
                }
                return (current with { Entry = entry, Revision = checked(current.Revision + 1) }, true);
            }, ct).ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
    }
}
