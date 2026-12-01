using LMUPowerPack.Lmu;
using LMUPowerPack.Domain;

namespace LMUPowerPack.App.Ui;

public sealed record LmuGarageCar(string Name, IReadOnlyList<LmuAsset> Entries, LmuAsset? Selection, string? Season)
{
    public bool Owned => Entries.Any(entry => entry.Owned);
    public string ContentLabel => Entries.Any(entry => entry.DlcAppId == 0) ? "BASE GAME"
        : string.Join(" / ", Entries.Where(entry => entry.DlcAppId is > 0)
            .Select(entry => entry.DlcAppId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) switch
            {
                Gt3Catalog.Pack3SteamAppId => Gt3Catalog.Pack3Name,
                Gt3Catalog.Pack4SteamAppId => Gt3Catalog.Pack4Name,
                Gt3Catalog.Pack5SteamAppId => Gt3Catalog.Pack5Name,
                var id => $"Steam DLC {id}"
            }).Distinct().DefaultIfEmpty("DLC information unavailable"));
    public string UnavailableHint => ContentLabel == "BASE GAME" ? "Base game · no DLC required"
        : ContentLabel == "DLC information unavailable" ? ContentLabel : $"{ContentLabel} required";
}

public static class LmuGarageProjection
{
    public static IReadOnlyList<LmuGarageCar> Build(IReadOnlyList<LmuAsset> assets,
        string? selectedId, string preferredSeason, string preferredCarId)
        => BuildCore(assets, selectedId, preferredSeason, preferredCarId, false);

    public static IReadOnlyList<LmuGarageCar> BuildAll(IReadOnlyList<LmuAsset> assets,
        string? selectedId, string preferredSeason, string preferredCarId)
        => BuildCore(assets, selectedId, preferredSeason, preferredCarId, true);

    // A preference identifies a model; LMU uses different VEH ids for its seasonal liveries.
    // Never use this fallback for an already frozen attempt/series.
    public static LmuAsset? ResolveForSeason(IReadOnlyList<LmuAsset> assets, string? selectedId, string season)
    {
        var selected = assets.FirstOrDefault(asset => asset.Id == selectedId);
        if (selected is null) return null;
        var path = Path(selected);
        if (path.Length < 3) return null;
        return Build(assets, selectedId, season, "").FirstOrDefault(model =>
            model.Name.Equals(path[^1], StringComparison.OrdinalIgnoreCase))?.Selection;
    }

    public static bool IsOwnedInSeason(IReadOnlyList<LmuAsset> assets, string id, string season) =>
        Build(assets, id, season, "").Any(model => model.Entries.Any(car => car.Id == id && car.Owned));

    private static IReadOnlyList<LmuGarageCar> BuildCore(IReadOnlyList<LmuAsset> assets,
        string? selectedId, string preferredSeason, string preferredCarId, bool allSeasons)
    {
        // fullPathTree is a native name retained by ParseVehicles. Group liveries and
        // seasons by the game's model name, not our old hand-authored car catalog.
        return assets.Select(asset => (Asset: asset, Path: Path(asset)))
            .Where(entry => entry.Path.Length >= 3 && (allSeasons
                ? Season(entry.Path[0]) is not null : preferredSeason == "lmutour2026" || Season(entry.Path[0]) == preferredSeason) && entry.Path.Any(part =>
                part.Equals("GT3", StringComparison.OrdinalIgnoreCase)
                || part.Equals("LMGT3", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(entry => entry.Path[^1], StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var entries = group.Select(entry => entry.Asset).ToArray();
                var choice = group.Where(entry => entry.Asset.Owned && (preferredSeason == "lmutour2026" || Season(entry.Path[0]) is not null))
                    .OrderByDescending(entry => entry.Asset.Id == selectedId)
                    .ThenByDescending(entry => entry.Asset.Id == preferredCarId)
                    .ThenByDescending(entry => Season(entry.Path[0]) == preferredSeason)
                    .ThenByDescending(entry => entry.Asset.IsPrimary)
                    .ThenBy(entry => entry.Asset.Id, StringComparer.Ordinal).FirstOrDefault();
                return new LmuGarageCar(group.Key, entries, choice.Asset,
                    choice.Asset is null ? null : Season(choice.Path[0]));
            }).OrderBy(car => car.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string[] Path(LmuAsset asset) => asset.Names
        .Select(name => name.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .FirstOrDefault(parts => parts.Length >= 3) ?? [];

    private static string? Season(string label)
    {
        var normalized = label.Replace(" ", "").ToLowerInvariant();
        return LmuSeasonContent.IsKnownSeason(normalized) ? normalized : null;
    }
}
