using System;
using System.Collections.Generic;
using System.Linq;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.App.Ui;

public readonly record struct LmuCatalogViewState(bool IsCurrent, bool HasSuccessfulCatalog, bool IsLoading, bool Failed)
{
    public static LmuCatalogViewState Initial => new(false, false, false, false);
    public LmuCatalogViewState BeginRefresh() => this with { IsCurrent = false, IsLoading = true, Failed = false };
    public LmuCatalogViewState Succeed() => new(true, true, false, false);
    public LmuCatalogViewState Fail() => this with { IsCurrent = false, IsLoading = false, Failed = true };
    public LmuCatalogViewState Cancel() => this with { IsCurrent = false, IsLoading = false, Failed = false };
}

/// <summary>Application-session evidence survives navigation; request and freshness remain view-owned.</summary>
public sealed class LmuCatalogSessionState
{
    public IReadOnlyList<LmuAsset> Tracks { get; private set; } = Array.Empty<LmuAsset>();
    public IReadOnlyList<LmuAsset> Cars { get; private set; } = Array.Empty<LmuAsset>();
    public bool HasSuccessfulCatalog { get; private set; }

    public void RememberSuccess(IReadOnlyList<LmuAsset> tracks, IReadOnlyList<LmuAsset> cars)
    {
        Tracks = tracks.ToArray();
        Cars = cars.ToArray();
        HasSuccessfulCatalog = true;
    }

    // Mounting a view never makes old choices fresh or starts a request.
    public LmuCatalogViewState CreateViewState() => new(false, HasSuccessfulCatalog, false, false);
}

/// <summary>Pure selection policy used by the UI; it performs no REST calls.</summary>
public static class LmuCatalogSelectionState
{
    public static bool CanUse(string? selectedId, IReadOnlyList<LmuAsset> latestSuccessfulCatalog, bool hasSuccessfulCatalog) =>
        !string.IsNullOrWhiteSpace(selectedId)
        && (!hasSuccessfulCatalog || latestSuccessfulCatalog.Any(asset =>
            string.Equals(asset.Id, selectedId, StringComparison.Ordinal) && asset.Owned));

    public static string Availability(string? selectedId, IReadOnlyList<LmuAsset> latestSuccessfulCatalog, bool hasSuccessfulCatalog, string assetLabel)
    {
        if (string.IsNullOrWhiteSpace(selectedId)) return $"Choose a game-reported {assetLabel}.";
        if (!hasSuccessfulCatalog) return $"Saved {assetLabel} ID retained · not checked against the game in this app session.";
        var asset = latestSuccessfulCatalog.FirstOrDefault(value => string.Equals(value.Id, selectedId, StringComparison.Ordinal));
        if (asset is null) return $"Saved {assetLabel} ID retained, but it was not present in the latest game catalog. Refresh and choose another.";
        return asset.Owned
            ? $"Selected {assetLabel} is listed as available by the game. This is not a Steam entitlement check."
            : $"Saved {assetLabel} ID retained, but the game reports it unavailable. Choose an available option.";
    }

    public static bool CanPersistChoice(string? selectedId, IReadOnlyList<LmuAsset> currentCatalog, bool catalogFresh) =>
        string.IsNullOrWhiteSpace(selectedId)
        || (catalogFresh && currentCatalog.Any(asset => asset.Id == selectedId && asset.Owned));
}

public static class LmuResultsPresentation
{
    /// <summary>A failed/corrupt store must be rendered as an error, never as a successful empty result.</summary>
    public static bool HasStorageError(LmuRun? run, string? storageError) =>
        run is null && !string.IsNullOrWhiteSpace(storageError);
}
