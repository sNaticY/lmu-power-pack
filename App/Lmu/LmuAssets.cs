// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuAssets.cs
// Namespace AceCareer.Adapters.Racing.Lmu -> LMUPowerPack.Lmu. No licence file in source; reuse authorised.

using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu;

/// <summary>
/// A track or car as the game itself lists it. Both are read from the running game rather than
/// assumed, because content ownership varies per install and picking unowned content succeeds
/// at the API level while breaking everything downstream.
/// </summary>
/// <param name="Id">
/// The simulator-native asset id: a 40-char hex string for tracks, a VEH file stem
/// (e.g. <c>63_25_IRON3E8BB8AD</c>) for cars.
/// </param>
/// <param name="Names">Every name the game uses for it, for fuzzy matching and for result-file cross-checks.</param>
/// <param name="SceneDesc">
/// Tracks only (empty for cars): the event identifier, <c>&lt;track&gt;&lt;series&gt;[_&lt;layout&gt;]</c>
/// such as <c>SPAWEC</c> or <c>SPAELMS</c>. It is also in <see cref="Names"/>, but
/// <c>getDefaultPresetForTrack</c> takes exactly this string and nothing else, so it cannot be
/// left to be guessed back out of the name list.
/// </param>
/// <param name="IsPrimary">
/// Cars only: the game's <c>primaryVehFile</c> flag. One record covers both kinds and these last
/// two fields are each meaningful for only one of them.
/// </param>
public sealed record LmuAsset(
    string Id,
    string Name,
    IReadOnlyList<string> Names,
    bool Owned,
    string SceneDesc = "",
    bool IsPrimary = false)
{
    public int? DlcAppId { get; init; }
    public string? VehicleFile { get; init; }

    public bool Matches(string query) =>
        string.Equals(Id, query, StringComparison.OrdinalIgnoreCase)
        || Names.Any(name => string.Equals(name, query, StringComparison.OrdinalIgnoreCase));

    /// <summary>Fallback used only when no id or exact name matched.</summary>
    public bool ContainsName(string query) =>
        Names.Any(name => name.Contains(query, StringComparison.OrdinalIgnoreCase)
                       || query.Contains(name, StringComparison.OrdinalIgnoreCase));
}

public static class LmuAssets
{
    /// <summary>
    /// Reads a track list. <b>Two endpoints answer with one, and they do not share a schema</b> —
    /// the launch chain reads <c>GET /rest/sessions/getTracksInSeries</c> (the active season's
    /// events) while the debug page's asset export still reads the season-blind
    /// <c>GET /rest/race/track</c> (all of them). Only <c>id</c> and <c>sceneDesc</c> are spelled
    /// the same on both, so everything else is read under either name.
    /// <para>
    /// Ownership is the trap: <c>owned</c> on <c>/rest/race/track</c>, but <c>isOwned</c> on
    /// <c>getTracksInSeries</c> (as on vehicles). Reading only the first made every in-series track
    /// parse as unowned, which <see cref="Resolve"/> turns into "no track matches".
    /// </para>
    /// </summary>
    public static IReadOnlyList<LmuAsset> ParseTracks(JsonNode? json) =>
        ParseList(json, node =>
        {
            var sceneDesc = Text(node, "sceneDesc");
            var name = FirstText(node, "name", "eventName", "grandPrixName", "properTrackName", "trackName");
            return new LmuAsset(
                Id: Text(node, "id"),
                Name: name,
                Names: Distinct(
                    name,
                    Text(node, "shortName"),
                    Text(node, "eventName"),
                    Text(node, "grandPrixName"),
                    Text(node, "properTrackName"),
                    Text(node, "trackName"),
                    sceneDesc),
                Owned: Bool(node, "owned") || Bool(node, "isOwned"),
                SceneDesc: sceneDesc)
            {
                DlcAppId = node["dlcAppID"] is JsonValue value && value.TryGetValue<int>(out var appId) ? appId : null
            };
        });

    /// <summary>
    /// Reads a vehicle list — <c>POST /rest/sessions/getAllAvailableVehicles</c> filtered to the
    /// active season in the launch chain, <c>GET /rest/sessions/getAllVehicles</c> (every season)
    /// on the debug page. The <c>id</c> here is the VEH-file-style id that
    /// <c>SetCurrentVehicle</c> requires — deliberately not the 40-char hash <c>/rest/race/car</c>
    /// returns, which that endpoint rejects.
    /// </summary>
    public static IReadOnlyList<LmuAsset> ParseVehicles(JsonNode? json) =>
        ParseList(json, node =>
        {
            var description = Text(node, "desc");
            var fullPathTree = Text(node, "fullPathTree");
            return new LmuAsset(
                Id: Text(node, "id"),
                Name: description,
                Names: Distinct(description, Text(node, "vehicle"), fullPathTree, ModelOf(fullPathTree)),
                Owned: Bool(node, "isOwned"),
                IsPrimary: Bool(node, "primaryVehFile"))
            {
                DlcAppId = node["dlcAppID"] is JsonValue value && value.TryGetValue<int>(out var appId) ? appId : null,
                VehicleFile = Text(node, "vehFile")
            };
        });

    /// <summary>
    /// The car model out of <c>fullPathTree</c> ("ELMS 2025, GT3, Mercedes-AMG LMGT3" → the last
    /// part). The content pack names cars by model while the game lists one entry per team livery.
    /// <para>
    /// It is promoted to a full name rather than left to the containment fallback because model
    /// names nest: "Aston Martin Vantage AMR" is a prefix of "Aston Martin Vantage AMR LMGT3", and
    /// containment alone would let the GTE car resolve to the GT3 one.
    /// </para>
    /// </summary>
    private static string ModelOf(string fullPathTree)
    {
        var parts = fullPathTree.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[^1] : string.Empty;
    }

    /// <summary>
    /// Resolves a content-pack asset id against what the game has installed: exact id or name
    /// first, then a containment fallback for the hand-authored slugs that predate real ids.
    /// Unowned content is never returned — it is selectable through the API but breaks later.
    /// </summary>
    public static LmuAsset? Resolve(IReadOnlyList<LmuAsset> assets, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;

        var owned = assets.Where(asset => asset.Owned).ToList();
        return owned.FirstOrDefault(asset => asset.Matches(query))
            ?? owned.FirstOrDefault(asset => asset.ContainsName(query));
    }

    private static IReadOnlyList<LmuAsset> ParseList(JsonNode? json, Func<JsonNode, LmuAsset> map)
    {
        if (json is not JsonArray array) return [];

        return array.OfType<JsonNode>()
            .Select(map)
            .Where(asset => asset.Id.Length > 0)
            .ToList();
    }

    private static IReadOnlyList<string> Distinct(params string[] names) =>
        names.Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Tolerates a property being absent, null or a non-string. The vehicle list alone carries
    /// nulls in fields that are strings on other entries, and one such entry must not take down
    /// the whole catalogue.
    /// </summary>
    private static string Text(JsonNode node, string property) =>
        node[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    /// <summary>The first of <paramref name="properties"/> the node actually carries, for fields the two track endpoints spell differently.</summary>
    private static string FirstText(JsonNode node, params string[] properties)
    {
        foreach (var property in properties)
        {
            var text = Text(node, property);
            if (text.Length > 0) return text;
        }

        return string.Empty;
    }

    private static bool Bool(JsonNode node, string property) =>
        node[property]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
}
