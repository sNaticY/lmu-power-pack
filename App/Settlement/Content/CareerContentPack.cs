using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.Settlement.Content;

public sealed record CareerContentGoal(string Id, string Title, int Stars, GoalPredicate Predicate);
public sealed record CareerRouteCell(int Column, int Row);
/// <summary>
/// One authored series round. Execution is optional and falls back to the node profile; when
/// present it freezes that round's own season/track/layout/sessions. Dispatch optionally supplies
/// the exact machine mapping for that round only.
/// </summary>
public sealed record CareerContentRound(
    string Id,
    string Title,
    string Venue,
    CareerContentGoal[] Goals,
    ExecutionProfile? Execution = null,
    DispatchProfile? Dispatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DescriptionZh = null);
public sealed record CareerContentNode(
    string Id, string Title, string Venue, double X, double Y, string Notes,
    LicenseGrade RequiredGrade, int StarsRequired, string[] Prerequisites,
    string StageId, string StageTitle, CareerContentGoal[] Goals, ExecutionProfile Execution,
    DispatchProfile? Dispatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, CareerRouteCell[]>? ConnectionRoutes = null,
    EventType Type = EventType.Single,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CareerContentRound[]? Rounds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DescriptionZh = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Logo = null)
{
    public EventContent Build(string version, string rules)
    {
        var rounds = Type == EventType.Championship && Rounds is { Length: > 0 } ? Rounds : null;
        var executions = rounds is null
            ? [Execution]
            : rounds.Select(round => round.Execution ?? Execution).ToArray();
        StageDefinition Stage(int index, string id, string title, string venue, CareerContentGoal[] goals) =>
            new(new(id), title, goals.Select(g => new GoalDefinition(new(g.Id), g.Title, g.Stars, g.Predicate)).ToArray())
            {
                RaceInfo = new(venue, "Qualifying + Race",
                    (int)executions[index].Sessions.Single(s => s.Kind == SessionKind.Race).Length.TotalMinutes)
            };
        var stages = rounds is null
            ? new[] { Stage(0, StageId, StageTitle, Venue, Goals) }
            : rounds.Select((round, index) => Stage(index, round.Id, round.Title, round.Venue, round.Goals)).ToArray();
        // Every authored round's exact track/season is required content: settlement later validates
        // the frozen round profile rather than assuming one shared venue.
        var definition = new EventDefinition(new(Id), Title, Type, RequiredGrade,
            StarsRequired, Prerequisites.Select(id => new EventId(id)).ToArray(),
            OwnershipRequirements.Of(
                tracks: executions.Select(execution => execution.TrackAssetId).Distinct(StringComparer.Ordinal),
                seasons: executions.Select(execution => execution.Season).Distinct(StringComparer.Ordinal)),
            stages,
            Type == EventType.Championship && Rounds is { Length: > 0 }
                ? Goals.Select(g => new GoalDefinition(new(g.Id), g.Title, g.Stars, g.Predicate)).ToArray() : []);
        var content = new EventContent(version, rules, definition,
            FrozenOfficialEvent.Capture(definition, rules), executions[0],
            new ContentProvenance("Authored career JSON", [], [], []),
            new ContentCatalog([definition]));
        return rounds is null ? content : content with
        {
            StageExecutions = rounds.Select((round, index) => new StageExecution(
                stages[index].Id, executions[index], round.Dispatch ?? Dispatch)).ToImmutableArray()
        };
    }
}

public sealed record CareerContentPack(int SchemaVersion, string ContentVersion, string RulesVersion, CareerContentNode[] Events)
{
    public CareerContentPack ReplaceNode(string oldId, CareerContentNode replacement)
    {
        if (!Events.Any(n => n.Id == oldId)) throw new InvalidDataException("Unknown event: " + oldId);
        replacement = replacement with { Id = replacement.Id.Trim() };
        var updated = this with { Events = Events.Select(n =>
        {
            var node = n.Id == oldId ? replacement : n;
            if (oldId == replacement.Id) return node;
            return node with {
                Prerequisites = node.Prerequisites.Select(id => id == oldId ? replacement.Id : id).ToArray(),
                ConnectionRoutes = node.ConnectionRoutes?.ToDictionary(r => r.Key == oldId ? replacement.Id : r.Key, r => r.Value)
            };
        }).ToArray() };
        CareerContentStore.Validate(updated);
        return updated;
    }

    public CareerContentPack DeleteNode(string id)
    {
        if (Events.Length <= 1) throw new InvalidDataException("至少保留一个生涯节点。");
        var references = Events.Where(n => n.Prerequisites.Contains(id)).Select(n => n.Title).ToArray();
        if (references.Length > 0) throw new InvalidDataException("请先移除以下节点的前置引用：" + string.Join("、", references));
        var updated = this with { Events = Events.Where(n => n.Id != id).ToArray() };
        CareerContentStore.Validate(updated);
        return updated;
    }
}

/// <summary>Human-editable content only; never stores player progress, results or ownership.</summary>
public sealed class CareerContentStore : IOfficialEventContentSource
{
    public const string RequiredContentVersion = "gt3-learning-map-2026-11-13-v2";
    public const string RequiredRulesVersion = "official-star-predicates-v1";
    public static JsonSerializerOptions JsonOptions { get; } = CreateOptions();
    private readonly object _gate = new();
    private CareerContentPack _pack = new(1, "", "", []);
    private string? _diskDigest;
    private readonly bool _enforceShippedVersion;
    private readonly DispatchProfile? _machineProfile;
    private readonly TrackInstallCatalog? _trackInstalls;
    public string FilePath { get; }
    public string Error { get; private set; } = "";
    public CareerContentPack Pack { get { lock (_gate) return Clone(_pack); } }

    public CareerContentStore(string? path = null) : this(path, path is null, null, null) { }

    internal CareerContentStore(string? path, bool enforceShippedVersion,
        DispatchProfile? machineProfile = null, TrackInstallCatalog? trackInstalls = null)
    {
        _enforceShippedVersion = enforceShippedVersion;
        _machineProfile = machineProfile;
        _trackInstalls = trackInstalls;
        FilePath = path ?? Path.Combine(AppContext.BaseDirectory, "Content", "careers.json");
        try
        {
            if (!File.Exists(FilePath))
                throw new InvalidDataException("Official career content is missing: " + FilePath);
            Reload();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        { Error = "Career content was not loaded; the file was left unchanged. " + ex.Message; }
    }

    public OfficialContentAvailability Resolve()
    {
        lock (_gate) return new(string.IsNullOrEmpty(Error), false, Error,
            new ContentCatalog(_pack.Events.Select(n => n.Build(_pack.ContentVersion, _pack.RulesVersion).Definition)));
    }

    public EventContent? Find(EventId id)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(Error)) return null;
            var node = _pack.Events.SingleOrDefault(n => n.Id == id.Value);
            return node?.Build(_pack.ContentVersion, _pack.RulesVersion);
        }
    }

    public EventContent? First
    {
        get
        {
            lock (_gate)
            {
                if (!string.IsNullOrEmpty(Error) || _pack.Events.Length == 0) return null;
                return _pack.Events[0].Build(_pack.ContentVersion, _pack.RulesVersion);
            }
        }
    }

    public EventContent Get(EventId id) => Find(id)
        ?? throw new InvalidDataException("Unknown career event: " + id.Value);

    public DispatchProfile? DispatchFor(EventId id)
    {
        lock (_gate)
        {
            var node = _pack.Events.SingleOrDefault(n => n.Id == id.Value);
            if (node is null) return null;
            var execution = node.Rounds is { Length: > 0 } ? node.Rounds[0].Execution ?? node.Execution : node.Execution;
            return ResolveDispatch(node.Dispatch, execution);
        }
    }

    /// <summary>Round-exact mapping; falls back to the node mapping when the round has none.</summary>
    public DispatchProfile? DispatchFor(EventId id, StageId stageId)
    {
        lock (_gate)
        {
            var node = _pack.Events.SingleOrDefault(n => n.Id == id.Value);
            if (node is null) return null;
            var round = node.Rounds?.FirstOrDefault(candidate => candidate.Id == stageId.Value);
            if (round is not null)
                return ResolveDispatch(round.Dispatch ?? node.Dispatch, round.Execution ?? node.Execution);
            // A series stage must exist in its authored rounds; never borrow the event-level
            // profile of a different venue. A single event has no round list and uses its profile.
            return node.Rounds is { Length: > 0 } ? null : ResolveDispatch(node.Dispatch, node.Execution);
        }
    }

    private DispatchProfile? ResolveDispatch(DispatchProfile? authored, ExecutionProfile? execution)
    {
        if (authored is not null) return authored;
        if (execution is null || _machineProfile is null || _trackInstalls is null) return null;
        return CareerDispatchBinder.Bind(_machineProfile, execution,
            _trackInstalls.Find(execution.TrackAssetId));
    }

    public static CareerContentPack Clone(CareerContentPack pack) =>
        JsonSerializer.Deserialize<CareerContentPack>(JsonSerializer.Serialize(pack, JsonOptions), JsonOptions)!;

    public void Reload()
    {
        lock (_gate)
        {
            var json = ReadFile();
            var pack = Parse(json);
            if (_enforceShippedVersion
                && (pack.ContentVersion != RequiredContentVersion
                    || pack.RulesVersion != RequiredRulesVersion))
                throw new InvalidDataException($"Unsupported career content version '{pack.ContentVersion}' "
                    + $"(rules '{pack.RulesVersion}'). This build supports only '{RequiredContentVersion}' "
                    + $"(rules '{RequiredRulesVersion}').");
            // On first load there is no published manifest; later reloads compare against the
            // previously loaded pack so recorded events cannot be silently redefined.
            Validate(pack, _diskDigest is null ? null : ContentManifest.Capture(
                _pack.Events.Select(n => n.Build(_pack.ContentVersion, _pack.RulesVersion).Definition)));
            _pack = pack; _diskDigest = Digest(json); Error = "";
        }
    }

    public void Save(CareerContentPack pack)
        => SaveCore(pack, null);

    // The development editor may change unused identities; recorded formal events stay immutable.
    public void SaveDraft(CareerContentPack pack, IReadOnlySet<EventId> recordedEvents)
        => SaveCore(pack, recordedEvents);

    private void SaveCore(CareerContentPack pack, IReadOnlySet<EventId>? recordedEvents)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(Error))
                throw new InvalidDataException("Career content is unavailable: " + Error);
            pack = Clone(pack);
            var protectedNodes = _pack.Events.Where(n => recordedEvents is null || recordedEvents.Contains(new(n.Id))).ToArray();
            if (protectedNodes.Any(n => !pack.Events.Any(next => next.Id == n.Id)))
                throw new InvalidDataException("已有正式记录的节点不能删除或更改 ID。请添加新节点。");
            Validate(pack, ContentManifest.Capture(protectedNodes.Select(n => n.Build(_pack.ContentVersion, _pack.RulesVersion).Definition)));
            // Authoring boundary: new or semantically changed goals are always one star. Unchanged
            // legacy goals retain their stored title/stars so old packs and award history stay intact.
            ValidateAuthoringStars(pack, _pack);
            if (!File.Exists(FilePath) || Digest(ReadFile()) != _diskDigest)
                throw new IOException("JSON is missing or changed on disk. Reload before saving; external edits were not overwritten.");
            var json = JsonSerializer.Serialize(pack, JsonOptions) + "\n";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Replace(temp, FilePath, FilePath + ".bak");
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            _pack = pack; _diskDigest = Digest(json); Error = "";
        }
    }

    private string ReadFile()
    {
        if (new FileInfo(FilePath).Length > 4 * 1024 * 1024) throw new InvalidDataException("Career JSON exceeds 4 MiB.");
        return File.ReadAllText(FilePath);
    }
    private static string Digest(string json) => OfficialCareerStore.PayloadFingerprint(json);
    public static CareerContentPack Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        RejectDuplicates(document.RootElement);
        var pack = JsonSerializer.Deserialize<CareerContentPack>(json, JsonOptions) ?? throw new InvalidDataException("Empty content pack.");
        Validate(pack);
        return pack;
    }
    public static void Validate(CareerContentPack pack, ContentManifest? previous = null)
    {
        if (pack.SchemaVersion != 1 || string.IsNullOrWhiteSpace(pack.ContentVersion) || string.IsNullOrWhiteSpace(pack.RulesVersion)
            || pack.Events is not { Length: > 0 and <= 200 }) throw new InvalidDataException("Expected schemaVersion 1, versions and 1–200 events.");
        foreach (var n in pack.Events)
        {
            if (n is not null && (!Enum.IsDefined(n.Type) || n.Rounds is { Length: > 20 }
                || n.Rounds is { } rounds && rounds.Any(r => r is null || string.IsNullOrWhiteSpace(r.Id)
                    || string.IsNullOrWhiteSpace(r.Title) || string.IsNullOrWhiteSpace(r.Venue) || r.Goals is null
                    || r.Goals.Any(g => g is null || string.IsNullOrWhiteSpace(g.Title) || g.Stars is < 1 or > 100 || g.Predicate?.IsSupported != true))))
                throw new InvalidDataException("Invalid championship rounds: " + n.Id);
            // Node-local identity, position, gates and goals only. The execution profile contract
            // (identity fields, layout, AI, Q+R sessions) is validated once by ValidateProfile below.
            if (n is null || string.IsNullOrWhiteSpace(n.Id) || n.Id.Contains(',') || string.IsNullOrWhiteSpace(n.StageId) || string.IsNullOrWhiteSpace(n.StageTitle)
                || string.IsNullOrWhiteSpace(n.Title) || string.IsNullOrWhiteSpace(n.Venue)
                || !double.IsFinite(n.X) || !double.IsFinite(n.Y) || n.X is < 0 or > 10000 || n.Y is < 0 or > 10000
                || n.Notes is null || n.Prerequisites is null || n.Goals is not { Length: > 0 }
                || n.Goals.Any(g => g is null || string.IsNullOrWhiteSpace(g.Title) || g.Stars is < 1 or > 100 || g.Predicate?.IsSupported != true)
                || !Enum.IsDefined(n.RequiredGrade) || n.StarsRequired < 0 || n.Execution is null)
                throw new InvalidDataException("Invalid event identity, position, gates or goals: " + n?.Id);
            if (n.ConnectionRoutes is { } routes && (routes.Count > n.Prerequisites.Length || routes.Any(route =>
                !n.Prerequisites.Contains(route.Key) || route.Value is null || route.Value.Length > 128
                || route.Value.Any(cell => cell is null || cell.Column is < 0 or > 89 || cell.Row is < 0 or > 89))))
                throw new InvalidDataException(n.Id + ": connection routes must reference a prerequisite and contain up to 128 grid cells (column/row 0–89).");
            ValidateProfile(n.Id, n.Execution);
            var isChampionship = n.Type == EventType.Championship;
            if (n.Type == EventType.Championship && n.Rounds is not { Length: >= 2 })
                throw new InvalidDataException(n.Id
                    + ": a championship requires at least two authored rounds. Add the missing rounds or save the node as a single event.");
            if (n.Type == EventType.Single && n.Rounds is { Length: > 0 })
                throw new InvalidDataException(n.Id
                    + ": a single event cannot carry championship rounds; remove them or switch the node to a championship.");
            if (isChampionship)
            {
                foreach (var round in n.Rounds!)
                    if (round.Execution is { } roundExecution) ValidateProfile(n.Id + "/" + round.Id, roundExecution);
                // Overall progress is cumulative Grand Prix points, never a silently reused
                // final-round position goal. Round goals stay round-local achievements.
                foreach (var goal in n.Goals)
                    if (goal.Predicate?.Kind != GoalPredicateKind.ChampionshipPointsAtLeast
                        || goal.Predicate.MinimumPoints is not (>= 1 and <= 999))
                        throw new InvalidDataException(n.Id
                            + ": a series overall goal must use ChampionshipPointsAtLeast with minimumPoints. "
                            + "Convert legacy finish/position templates to a points threshold; "
                            + "final-round position is never silently awarded as series progress.");
                foreach (var round in n.Rounds!)
                    if (round.Goals.Any(goal => goal.Predicate?.Kind is
                            GoalPredicateKind.ChampionshipPointsAtLeast))
                        throw new InvalidDataException(n.Id + "/" + round.Id
                            + ": round goals are round-local; championship points goals belong to the overall series goals.");
            }
            if (n.Dispatch is { } dispatch && (dispatch.ReviewedMapping is null || !DispatchProfile.IsSupportedVersion(dispatch.ProfileVersion)
                || !n.Build(pack.ContentVersion, pack.RulesVersion).ForCar(dispatch.ReviewedMapping.CarAssetId)
                .ResolveExecutionMapping(dispatch.ReviewedMapping).IsReady || !Path.IsPathFullyQualified(dispatch.SaveRoot)
                || string.IsNullOrWhiteSpace(dispatch.ExpectedPlayerName) || dispatch.Sessions.IsDefaultOrEmpty
                || !dispatch.Sessions.Select(s => s.Kind).SequenceEqual(new[] { SessionKind.Qualifying, SessionKind.Race })
                || dispatch.Sessions.Any(s => s is null || string.IsNullOrWhiteSpace(s.ExpectedScene) || string.IsNullOrWhiteSpace(s.ExpectedPlayerVehicleDisplay))))
                throw new InvalidDataException(n.Id + ": invalid exact machine dispatch mapping.");
            if (isChampionship)
                foreach (var round in n.Rounds!)
                    if (round.Dispatch is { } roundDispatch
                        && (roundDispatch.ReviewedMapping is null || !DispatchProfile.IsSupportedVersion(roundDispatch.ProfileVersion)
                            || !n.Build(pack.ContentVersion, pack.RulesVersion).ForCar(roundDispatch.ReviewedMapping.CarAssetId)
                                .ForStage(new StageId(round.Id))
                                .ResolveExecutionMapping(roundDispatch.ReviewedMapping).IsReady
                            || !Path.IsPathFullyQualified(roundDispatch.SaveRoot)
                            || string.IsNullOrWhiteSpace(roundDispatch.ExpectedPlayerName)
                            || roundDispatch.Sessions.IsDefaultOrEmpty
                            || !roundDispatch.Sessions.Select(s => s.Kind).SequenceEqual(new[] { SessionKind.Qualifying, SessionKind.Race })
                            || roundDispatch.Sessions.Any(s => s is null || string.IsNullOrWhiteSpace(s.ExpectedScene)
                                || string.IsNullOrWhiteSpace(s.ExpectedPlayerVehicleDisplay))))
                        throw new InvalidDataException(n.Id + "/" + round.Id + ": invalid exact machine dispatch mapping.");
        }
        var definitions = pack.Events.Select(n => n.Build(pack.ContentVersion, pack.RulesVersion).Definition).ToArray();
        var profiles = pack.Events.SelectMany(n => n.Execution is null ? [] : new[] { n.Execution }
            .Concat(n.Rounds?.Where(r => r.Execution is not null).Select(r => r.Execution!) ?? []));
        var owned = Ownership.Of(
            tracks: profiles.Select(profile => profile.TrackAssetId),
            seasons: profiles.Select(profile => profile.Season));
        var validation = ContentValidator.Validate(definitions, Enum.GetValues<LicenseGrade>().Max(), owned, previous);
        if (!validation.IsValid) throw new InvalidDataException(string.Join("; ", validation.Errors.Select(e => e.Message)));
    }

    /// <summary>
    /// Save-only authoring rule. Existing unchanged goals may keep legacy non-1 star values (and
    /// their raw titles) so old packs and already-recorded awards remain loadable and immutable.
    /// A new goal or any changed meaning must use the current one-star contract. This deliberately
    /// does not depend on the UI description formatter.
    /// </summary>
    private static void ValidateAuthoringStars(CareerContentPack next, CareerContentPack previous)
    {
        var previousGoals = previous.Events
            .SelectMany(AuthoredGoals)
            .ToDictionary(goal => (goal.EventId, goal.RoundId, goal.Goal.Id), goal => goal.Goal);
        foreach (var authored in next.Events.SelectMany(AuthoredGoals))
        {
            var goal = authored.Goal;
            if (goal.Stars == 1)
                continue;
            if (previousGoals.TryGetValue((authored.EventId, authored.RoundId, goal.Id), out var old)
                && old == goal)
                continue;
            throw new InvalidDataException(
                $"Goal '{goal.Id}' is new or changed and must award exactly 1 star; "
                + "unchanged legacy goals keep their stored title/stars.");
        }
    }

    private static IEnumerable<(string EventId, string? RoundId, CareerContentGoal Goal)> AuthoredGoals(
        CareerContentNode node)
    {
        foreach (var goal in node.Goals)
            yield return (node.Id, null, goal);
        if (node.Rounds is not { } rounds)
            yield break;
        foreach (var round in rounds)
            foreach (var goal in round.Goals)
                yield return (node.Id, round.Id, goal);
    }

    /// <summary>
    /// The single execution-profile contract shared by node and round profiles: identity/layout/AI,
    /// Q+R sessions, setup-request validity and weather/timing shape. Node/event-specific identity,
    /// goals, routing and dispatch constraints stay in <see cref="Validate"/>.
    /// </summary>
    private static void ValidateProfile(string owner, ExecutionProfile execution)
    {
        if (execution.Rules is { IsValid: false }) throw new InvalidDataException(owner + ": invalid race rules.");
        if (execution.Ai?.IsConsistent != true || execution.Layout is null
            || string.IsNullOrWhiteSpace(execution.Season) || string.IsNullOrWhiteSpace(execution.TrackAssetId)
            || string.IsNullOrWhiteSpace(execution.CarAssetId) || execution.CarClass != "LMGT3"
            || execution.GridClasses.IsDefaultOrEmpty
            || execution.GridClasses.Distinct().Count() != execution.GridClasses.Length
            || execution.GridClasses.Any(c => !LmuSeasonContent.GridFiltersFor(execution.Season).Contains(c))
            || execution.Layout.TurnCount <= 0 || string.IsNullOrWhiteSpace(execution.Layout.LayoutKey)
            || string.IsNullOrWhiteSpace(execution.Layout.Source) || string.IsNullOrWhiteSpace(execution.Layout.RulesVersion)
            || execution.Sessions.IsDefault || execution.Sessions.Any(s => s is null || s.Road is null
                || s.Weather.IsDefault || s.Weather.Any(w => w is null))
            || !execution.Sessions.Select(s => s.Kind).SequenceEqual(new[] { SessionKind.Qualifying, SessionKind.Race }))
            throw new InvalidDataException(owner + ": invalid identity, layout, AI or Q+R profile.");
        var errors = LmuSimulatorBridge.Validate(execution.ToWeekendSetupRequest());
        if (errors.Count > 0) throw new InvalidDataException(owner + ": " + string.Join(" ", errors));
        if (execution.Sessions.Any(s => s.Weather.Length != 5 || s.Length.TotalMinutes != Math.Round(s.Length.TotalMinutes)
            || s.Weather.Any(w => w.Temperature is < -20 or > 60)))
            throw new InvalidDataException(owner + ": use whole minutes, five weather points, temperature −20…60 °C.");
    }
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true, IgnoreReadOnlyProperties = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }
    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in element.EnumerateObject())
            { if (!names.Add(p.Name)) throw new InvalidDataException("Duplicate JSON key: " + p.Name); RejectDuplicates(p.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }
}
