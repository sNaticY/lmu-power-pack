using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.Settlement.Content;

/// <summary>Install-relative location of one reviewed LMU venue.</summary>
public sealed record TrackInstallMapping(
    string TrackAssetId,
    string SceneDesc,
    string RelativeTrackData);

/// <summary>
/// Read-only machine mapping from authored track ids to the installed LMU layout. This is not
/// career content; a missing entry simply means no exact dispatch mapping can be bound.
/// </summary>
public sealed class TrackInstallCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly ImmutableDictionary<string, TrackInstallMapping> _byTrack;

    private TrackInstallCatalog(ImmutableDictionary<string, TrackInstallMapping> byTrack) =>
        _byTrack = byTrack;

    public static TrackInstallCatalog Empty { get; } =
        new(ImmutableDictionary.Create<string, TrackInstallMapping>(StringComparer.Ordinal));

    public static TrackInstallCatalog Load(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "Content", "track-installs.json");
        if (!File.Exists(path)) return Empty;
        var entries = JsonSerializer.Deserialize<TrackInstallMapping[]>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("Track install catalog is empty.");
        var byTrack = ImmutableDictionary.CreateBuilder<string, TrackInstallMapping>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.TrackAssetId)
                || string.IsNullOrWhiteSpace(entry.SceneDesc)
                || string.IsNullOrWhiteSpace(entry.RelativeTrackData)
                || !byTrack.TryAdd(entry.TrackAssetId.Trim(), entry))
                throw new InvalidDataException("Track install catalog has a blank or duplicate entry.");
        }
        return new TrackInstallCatalog(byTrack.ToImmutable());
    }

    public TrackInstallMapping? Find(string? trackAssetId) =>
        trackAssetId is not null && _byTrack.TryGetValue(trackAssetId, out var mapping) ? mapping : null;
}

/// <summary>Binds a reviewed machine profile to one event's exact track and installed layout.</summary>
public static class CareerDispatchBinder
{
    public static DispatchProfile? Bind(
        DispatchProfile? template, ExecutionProfile execution, TrackInstallMapping? install)
    {
        if (template is null || install is null) return null;
        var userData = Path.GetDirectoryName(template.SaveRoot);
        var installRoot = userData is null ? null : Path.GetDirectoryName(userData);
        if (installRoot is null) return null;
        var trackData = Path.Combine(installRoot, "Installed", "Locations",
            install.RelativeTrackData.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(trackData)) return null;

        var vehicleDisplay = template.Sessions.FirstOrDefault()?.ExpectedPlayerVehicleDisplay;
        return template with
        {
            ReviewedMapping = template.ReviewedMapping with
            {
                TrackAssetId = execution.TrackAssetId,
                CarAssetId = execution.CarAssetId,
                VehicleFile = execution.CarAssetId + ".VEH",
                TrackData = trackData,
                SceneDesc = install.SceneDesc,
                Provenance = "Reviewed installed venue mapping"
            },
            Sessions = template.Sessions.Select(session => session with
            {
                ExpectedScene = install.SceneDesc,
                ExpectedPlayerVehicleDisplay = vehicleDisplay ?? session.ExpectedPlayerVehicleDisplay
            }).ToImmutableArray()
        };
    }
}
