using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Settlement.Content;

/// <summary>
/// Fixed product calibration session, loaded from Content/placement.json. It is not career content
/// and never appears in the career map; it exists only to produce the solo qualifying profile used
/// to establish a player's initial AI.
/// </summary>
public sealed class PlacementContent
{
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Content", "placement.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public EventContent? Content { get; }
    public TrackInstallMapping? TrackInstall { get; }
    public string Error { get; }
    public bool IsReady => Content is not null && TrackInstall is not null && Error.Length == 0;

    private PlacementContent(EventContent? content, TrackInstallMapping? install, string error)
    {
        Content = content;
        TrackInstall = install;
        Error = error;
    }

    internal static PlacementContent ForTest(EventContent content, TrackInstallMapping install) =>
        new(content, install, "");

    public static PlacementContent Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path))
                throw new InvalidDataException("Placement content is missing: " + path);
            var file = JsonSerializer.Deserialize<PlacementFile>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException("Placement content is empty.");
            Validate(file);
            var execution = Execution(file);
            var definition = Definition(file);
            var content = new EventContent(
                file.ContentVersion, file.RulesVersion, definition,
                FrozenOfficialEvent.Capture(definition, file.RulesVersion),
                execution,
                new ContentProvenance("Placement content JSON", [], [], []),
                new ContentCatalog([definition]));
            return new PlacementContent(content, file.TrackInstall, "");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return new PlacementContent(null, null, "Placement content was not loaded: " + exception.Message);
        }
    }

    private static void Validate(PlacementFile file)
    {
        if (file.SchemaVersion != 1
            || string.IsNullOrWhiteSpace(file.ContentVersion)
            || string.IsNullOrWhiteSpace(file.RulesVersion)
            || string.IsNullOrWhiteSpace(file.Season)
            || string.IsNullOrWhiteSpace(file.TrackAssetId)
            || string.IsNullOrWhiteSpace(file.CarAssetId)
            || string.IsNullOrWhiteSpace(file.CarClass)
            || file.GridClasses is not { Length: > 0 }
            || file.GridClasses.Any(string.IsNullOrWhiteSpace)
            || !Enum.IsDefined(file.GridMode)
            || file.WearMultiplier <= 0
            || file.Ai is null
            || file.Ai.Minimum != 75 || file.Ai.Maximum != 100
            || file.Ai.Initial < file.Ai.Minimum || file.Ai.Initial > file.Ai.Maximum
            || file.Layout is null
            || string.IsNullOrWhiteSpace(file.Layout.LayoutKey)
            || file.Layout.TurnCount <= 0
            || string.IsNullOrWhiteSpace(file.Layout.Source)
            || string.IsNullOrWhiteSpace(file.Layout.RulesVersion)
            || file.TrackInstall is null
            || !string.Equals(file.TrackInstall.TrackAssetId, file.TrackAssetId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(file.TrackInstall.SceneDesc)
            || string.IsNullOrWhiteSpace(file.TrackInstall.RelativeTrackData)
            || file.Sessions is not { Length: > 0 }
            || file.Sessions.Any(session => session is null
                || !Enum.IsDefined(session.Kind)
                || session.Minutes <= 0
                || !Enum.IsDefined(session.StartTime)
                || !Enum.IsDefined(session.Sky)
                || !Enum.IsDefined(session.Water)
                || session.Temperature is < -20 or > 60))
            throw new InvalidDataException("Placement content requires schema 1, explicit identity, layout, install mapping and sessions.");
    }

    private static ExecutionProfile Execution(PlacementFile file)
    {
        var weather = ImmutableArray.CreateRange(Enumerable.Range(0, 5)
            .Select(_ => new LmuWeatherNode(file.Sessions[0].Sky,
                file.Sessions[0].Sky >= LmuSkyCover.Drizzle ? 100 : 0, file.Sessions[0].Temperature)));
        return new ExecutionProfile(
            file.Season,
            file.TrackAssetId,
            file.CarAssetId,
            file.CarClass,
            file.GridClasses.ToImmutableArray(),
            ParticipantCountExpectation: 0,
            new AiProfile(AiSource.Manual, file.Ai.Initial, 0,
                (int)Math.Clamp((long)file.Ai.Initial, file.Ai.Minimum, file.Ai.Maximum),
                file.Ai.Minimum, file.Ai.Maximum),
            file.Sessions.Select(session => new SessionProfile(
                session.Kind, TimeSpan.FromMinutes(session.Minutes),
                session.Kind == SessionKind.Qualifying ? weather
                    : weather.SetItem(0, weather[0] with { Temperature = session.Temperature }),
                new LmuRoadState(LmuTrackRubber.Natural, session.Water),
                session.StartTime)).ToImmutableArray(),
            file.WearMultiplier,
            new TrackLayoutProfile(file.Layout.LayoutKey, file.Layout.TurnCount,
                file.Layout.Source, file.Layout.RulesVersion),
            file.GridMode);
    }

    private static EventDefinition Definition(PlacementFile file) => new(
        new EventId("placement"),
        "Placement",
        EventType.Single,
        LicenseGrade.R,
        StarsRequired: 0,
        Prerequisites: [],
        OwnershipRequirements.Of(tracks: [file.TrackAssetId], seasons: [file.Season]),
        [
            new StageDefinition(new StageId("placement-stage"), "Placement qualifying",
                [new GoalDefinition(new StableGoalId("placement-finish"), "Complete placement qualifying",
                    1, GoalPredicate.Finished())])
            { RaceInfo = new StageRaceInfo("Placement", "Qualifying", file.Sessions[0].Minutes) }
        ],
        []);

    private sealed record PlacementFile(
        int SchemaVersion,
        string ContentVersion,
        string RulesVersion,
        string Season,
        string TrackAssetId,
        string CarAssetId,
        string CarClass,
        string[] GridClasses,
        LmuGridMode GridMode,
        int WearMultiplier,
        PlacementAiFile Ai,
        PlacementLayoutFile Layout,
        TrackInstallMapping TrackInstall,
        PlacementSessionFile[] Sessions);

    private sealed record PlacementAiFile(int Initial, int Minimum, int Maximum);
    private sealed record PlacementLayoutFile(string LayoutKey, int TurnCount, string Source, string RulesVersion);
    private sealed record PlacementSessionFile(
        SessionKind Kind, int Minutes, LmuRaceStartTime StartTime, int Temperature,
        LmuSkyCover Sky, LmuStandingWater Water);
}
