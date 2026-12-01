using System.Text.Json;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Lmu;

public sealed record LmuGridPreviewEntry(string Season, string TrackAssetId, string SceneDesc,
    string TrackName, string[] GridClasses, LmuGridMode GridMode, int OpponentCount,
    Dictionary<string, int> Classes);

public sealed record LmuGridPreviewDocument(int SchemaVersion, DateTimeOffset CollectedAtUtc,
    string SourceBuild, LmuGridPreviewEntry[] Entries, string[] Warnings);

/// <summary>Approximate, display-only facts. Never used to authorize or configure a race.</summary>
public sealed class LmuGridPreviewCatalog
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };
    private readonly Dictionary<string, LmuGridPreview> previews = new(StringComparer.Ordinal);
    public string? LoadError { get; }

    public LmuGridPreviewCatalog(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "Content", "grid-previews.json");
        try
        {
            var document = JsonSerializer.Deserialize<LmuGridPreviewDocument>(File.ReadAllText(path), JsonOptions);
            if (document is not { SchemaVersion: 1, Entries: not null }) throw new InvalidDataException("Unsupported opponent preview configuration.");
            foreach (var entry in document.Entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Season) || string.IsNullOrWhiteSpace(entry.TrackAssetId)
                    || entry.GridClasses is not { Length: > 0 } || entry.GridClasses.Any(string.IsNullOrWhiteSpace)
                    || !Enum.IsDefined(entry.GridMode) || entry.OpponentCount < 0 || entry.Classes is null
                    || entry.Classes.Values.Any(count => count < 0)) continue;
                previews[Key(entry.Season, entry.TrackAssetId, entry.GridClasses, entry.GridMode)] =
                    new(entry.OpponentCount, entry.Classes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            LoadError = ex.Message;
        }
    }

    public LmuGridPreview Find(LmuWeekendSetupRequest request) => Find(request.Season ?? "", request.TrackAssetId ?? "", request.GridClasses, request.GridMode);

    public LmuGridPreview Find(string season, string trackAssetId, IEnumerable<string> classes, LmuGridMode mode) =>
        previews.TryGetValue(Key(season, trackAssetId, classes, mode), out var preview) ? preview
            : new(null, new Dictionary<string, int>(), LoadError ?? "This configuration has not been collected yet.");

    private static string Key(string season, string track, IEnumerable<string> classes, LmuGridMode mode) =>
        $"{season}|{track}|{mode}|{string.Join(',', classes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}";
}
