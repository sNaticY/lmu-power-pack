using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

public sealed record DispatchProfile(
    string ProfileVersion,
    ReviewedMapping ReviewedMapping,
    string SaveRoot,
    string ExpectedPlayerName,
    ImmutableArray<CareerSaveSessionConfiguration> Sessions,
    ImmutableDictionary<string, LmuSessionPhase> LifecycleTokens)
{
    public const string Version = "dispatch-profile-v1";
    /// <summary>Wire version emitted before the content registry release; still accepted on read.</summary>
    public const string LegacyVersion = "provisional-dispatch-v1";
    public static bool IsSupportedVersion(string? version) => version is Version or LegacyVersion;

    [JsonIgnore]
    public CareerDispatchConfiguration Configuration =>
        new(SaveRoot, ProfileVersion, ExpectedPlayerName, ReviewedMapping, Sessions);
}

public interface IDispatchProfileSource
{
    DispatchProfile? Current { get; }
    string Reason { get; }
}

/// <summary>Read once at composition. No auto-create, watching, inferred values or game file access.</summary>
public sealed class FileDispatchProfileSource : IDispatchProfileSource
{
    public DispatchProfile? Current { get; }
    public string Reason { get; }

    private const string FileName = "dispatch-profile.json";

    /// <summary>Read-only compatibility for profiles written before the file rename.</summary>
    private const string LegacyFileName = "provisional-dispatch.json";

    public FileDispatchProfileSource(string? path = null)
    {
        if (path is null)
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LMUPowerPack", "official");
            path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) path = Path.Combine(directory, LegacyFileName);
        }
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { Reason = "Reviewed dispatch profile is missing."; return; }
            if (info.Length > 65536) throw new InvalidDataException("Profile exceeds 64 KiB.");
            var json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json);
            RejectDuplicates(document.RootElement);
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };
            options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
            var profile = JsonSerializer.Deserialize<DispatchProfile>(json, options)
                ?? throw new InvalidDataException("Profile is null.");
            if (!DispatchProfile.IsSupportedVersion(profile.ProfileVersion)
                || profile.ReviewedMapping is null
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.TrackAssetId)
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.CarAssetId)
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.TrackData)
                || !Path.IsPathFullyQualified(profile.ReviewedMapping.TrackData)
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.SceneDesc)
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.VehicleFile)
                || !string.Equals(Path.GetFileNameWithoutExtension(profile.ReviewedMapping.VehicleFile),
                    profile.ReviewedMapping.CarAssetId, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(profile.ReviewedMapping.Provenance)
                || string.IsNullOrWhiteSpace(profile.SaveRoot) || !Path.IsPathFullyQualified(profile.SaveRoot)
                || string.IsNullOrWhiteSpace(profile.ExpectedPlayerName)
                || profile.Sessions.IsDefault || profile.Sessions.Length != 2
                || profile.Sessions.Any(s => s is null)
                || !profile.Sessions.Select(s => s.Kind).Order().SequenceEqual(
                    new[] { SessionKind.Qualifying, SessionKind.Race }.Order())
                || profile.Sessions.Any(s => string.IsNullOrWhiteSpace(s.ExpectedScene)
                    || string.IsNullOrWhiteSpace(s.ExpectedPlayerVehicleDisplay))
                || (profile.LifecycleTokens is { Count: > 0 } tokens && (tokens.Count != 2
                    || tokens.Any(p => string.IsNullOrWhiteSpace(p.Key)
                        || p.Key != p.Key.Trim() || p.Value is not (LmuSessionPhase.Qualifying or LmuSessionPhase.Race))
                    || tokens.Values.Distinct().Count() != 2)))
                throw new InvalidDataException("Profile requires versioned exact mapping, absolute paths, player identity and Q+R sessions; optional legacy Q/R tokens must be distinct.");
            Current = profile with { LifecycleTokens = (profile.LifecycleTokens
                ?? ImmutableDictionary<string, LmuSessionPhase>.Empty).WithComparers(StringComparer.Ordinal) };
            Reason = "Reviewed dispatch profile loaded.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ArgumentException or NotSupportedException)
        {
            Reason = "Reviewed dispatch profile rejected: " + exception.Message;
        }
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON property: " + property.Name);
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }
}
