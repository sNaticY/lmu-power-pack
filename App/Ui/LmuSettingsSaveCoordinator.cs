#nullable enable
using System;
using System.Threading.Tasks;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Ui;

/// <summary>A track or vehicle choice requested by the catalog panel.</summary>
public readonly record struct LmuAssetSelection(bool IsTrack, string? AssetId);

/// <summary>
/// Serializes the settings dialog's main-form save and catalog-selection saves. The build callback
/// runs only after the gate is acquired, so a queued/follow-up selection is derived from the latest
/// saved settings rather than a stale parameter snapshot.
/// </summary>
public sealed class LmuSettingsSaveCoordinator
{
    private readonly object sync = new();
    private bool saving;

    public bool IsSaving
    {
        get { lock (sync) return saving; }
    }

    public async Task<bool> SaveAsync(Func<LmuSettings> build, Func<LmuSettings, Task> persist)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(persist);

        lock (sync)
        {
            if (saving) return false;
            saving = true;
        }

        try
        {
            await persist(build());
            return true;
        }
        finally
        {
            lock (sync) saving = false;
        }
    }

    /// <summary>Applies only the asset fields to the latest saved snapshot; unsaved form edits are never merged.</summary>
    public static LmuSettings ApplyAssetSelection(LmuSettings latestSaved, LmuAssetSelection selection) =>
        selection.IsTrack
            ? latestSaved with { TrackAssetId = selection.AssetId }
            : latestSaved with { CarAssetId = selection.AssetId };
}
