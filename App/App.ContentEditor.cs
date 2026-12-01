using System.Collections.Immutable;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace LMUPowerPack.App;

public partial class App
{
    [Inject] private CareerContentStore ContentFiles { get; set; } = default!;
    private CareerContentPack? contentDraft;
    private CareerContentPack? loadedContent;
    private string selectedContentId = "";
    private StageId? selectedRoundId;
    private bool CanLaunchSelectedRound => selectedRoundId is null || selectedRoundId ==
        (careerCard?.Series?.StageId ?? careerCard?.Rounds.FirstOrDefault()?.Id);
    // Inspection never changes SelectedContent or the coordinator's current round.
    private CareerEventCardView? SelectedRoundProjection
    {
        get
        {
            if (selectedRoundId is not { } id || careerCard is not { } card
                || !card.Rounds.Any(round => round.Id == id) || EditorNode is not { } node) return null;
            var content = node.Build(VisibleContent.ContentVersion, VisibleContent.RulesVersion).ForStage(id);
            var execution = card.Series?.StageId == id ? card.Series.Execution : content.Execution;
            var round = card.Rounds.Single(round => round.Id == id);
            var goals = card.Goals.Where(goal => round.Goals.Any(target => target.Id == goal.GoalId)).ToImmutableArray();
            return card with { Title = round.Title, Venue = round.RaceInfo?.Venue ?? round.Title,
                TrackAssetId = execution.TrackAssetId, Season = execution.Season,
                GridMode = execution.GridMode, GridClasses = execution.GridClasses,
                AiEventDelta = execution.Ai.EventDelta,
                QualifyingMinutes = (int)(execution.Sessions.FirstOrDefault(session => session.Kind == SessionKind.Qualifying)?.Length.TotalMinutes ?? 0),
                RaceMinutes = (int)(execution.Sessions.FirstOrDefault(session => session.Kind == SessionKind.Race)?.Length.TotalMinutes ?? 0),
                IsDryDay = execution.Sessions.All(session => session.Road.Water == LMUPowerPack.Lmu.LmuStandingWater.Dry
                    && session.StartTime == LMUPowerPack.Lmu.LmuRaceStartTime.Afternoon && session.Weather.Length > 0
                    && session.Weather.All(weather => weather.Sky == LMUPowerPack.Lmu.LmuSkyCover.Clear && weather.RainChance == 0)),
                Goals = goals, AvailableStars = goals.Sum(goal => goal.Stars),
                ClaimedStars = card.Career is null ? null : goals.Where(goal => goal.Claimed).Sum(goal => goal.Stars) };
        }
    }
    private bool editorOpen, contentDirty, contentSaving;
    private string contentMessage = "";
    private string routeFromId = "";
    private bool routeDrawing, editingPrerequisites;
    private string SelectedRouteFrom => EditorNode?.Prerequisites.Contains(routeFromId) == true ? routeFromId
        : EditorNode?.Prerequisites.FirstOrDefault() ?? "";
    private static string ConnectionRouteJson(CareerContentNode node) =>
        System.Text.Json.JsonSerializer.Serialize(node.ConnectionRoutes, CareerContentStore.JsonOptions);
    private IEnumerable<CareerRouteCell> VisibleRouteCells => VisibleContent.Events
        .SelectMany(n => n.ConnectionRoutes?.Values.SelectMany(cells => cells) ?? Enumerable.Empty<CareerRouteCell>());
    private IJSObjectReference? editorModule;
    private DotNetObjectReference<App>? editorReference;
    private static bool EditorSupported
    {
        get
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }
    }
    private CareerContentPack LiveContent => loadedContent ??= ContentFiles.Pack;
    private CareerContentPack VisibleContent => editorOpen ? contentDraft ??= CareerContentStore.Clone(LiveContent) : LiveContent;
    private CareerContentNode? EditorNode => VisibleContent.Events.FirstOrDefault(n => n.Id == selectedContentId);
    private EventContent SelectedContent => CurrentRound(string.IsNullOrEmpty(ContentFiles.Error)
        && LiveContent.Events.FirstOrDefault(n => n.Id == selectedContentId) is { } node
            ? node.Build(LiveContent.ContentVersion, LiveContent.RulesVersion)
            : ContentFiles.First ?? throw new InvalidOperationException(
                "Official career content is unavailable."));
    private EventContent CurrentRound(EventContent content)
    {
        var selected = formalWorkspace?.Selected;
        return selected?.Summary.ActiveEventId == content.Definition.Id && selected.Series is { } series
            ? content.ForStage(series.StageId) with { Execution = series.Execution } : content;
    }
    private DispatchProfile? RoundDispatch(EventContent content)
    {
        var selected = formalWorkspace?.Selected;
        if (selected?.Summary.ActiveEventId == content.Definition.Id && selected.Series is { } frozen)
            return CareerUiProjection.FrozenSeriesDispatch(frozen);
        var stage = selected?.Summary.ActiveEventId == content.Definition.Id ? selected.Series?.StageId : null;
        stage ??= content.StageExecutions.IsDefaultOrEmpty ? null : content.StageExecutions[0].StageId;
        var profile = stage is { } id ? CareerCoordinator.DispatchProfileFor(content.Definition.Id, id)
            : CareerCoordinator.DispatchProfileFor(content.Definition.Id);
        return profile?.ReviewedMapping.TrackAssetId == content.Execution.TrackAssetId ? profile : null;
    }
    private IEnumerable<CareerContentNode> MapNodes => VisibleContent.Events;
    private LMUPowerPack.App.Ui.NodeAppearance MapAppearance(CareerContentNode node, CareerEventCardView card, Dictionary<(string Season, string? FrozenCar), bool> carAvailability, StageDefinition? round = null)
    {
        var built = CurrentRound(node.Build(VisibleContent.ContentVersion, VisibleContent.RulesVersion));
        var trackIds = round is null
            ? built.Definition.Stages.Select(stage => built.ExecutionFor(stage.Id).TrackAssetId).Distinct()
            : [built.ExecutionFor(round.Id).TrackAssetId];
        var tracks = trackIds.Select(id => Connection.CanUseCatalog
            ? Connection.State.Tracks.FirstOrDefault(track => track.Id == id) : null).ToArray();
        bool? tracksOwned = tracks.Any(track => track is { Owned: false }) ? false
            : tracks.Any(track => track is null) ? null : true;
        var frozen = formalWorkspace?.Selected is { } selected && selected.Summary.ActiveEventId == built.Definition.Id
            ? selected.Series : null;
        var seasons = round is not null ? new[] { built.ExecutionFor(round.Id).Season }
            : built.Definition.Stages.Select(stage => built.ExecutionFor(stage.Id).Season).Distinct();
        bool? carAvailable = Connection.CanUseCatalog ? seasons.All(season =>
        {
            var key = (season, frozen?.LockedCarAssetId);
            if (!carAvailability.TryGetValue(key, out var available))
                carAvailability[key] = available = frozen is not null
                    ? LMUPowerPack.App.Ui.LmuGarageProjection.IsOwnedInSeason(Connection.State.Cars, frozen.LockedCarAssetId, season)
                    : LMUPowerPack.App.Ui.LmuGarageProjection.ResolveForSeason(Connection.State.Cars, gt3SelectedId, season) is not null;
            return available;
        }) : null;
        return CareerNodeAppearance.For(card, tracksOwned, tracks.Any(track => track is { Owned: false, DlcAppId: > 0 }), round, carAvailable);
    }
    private static string NodePosition(CareerContentNode node) => FormattableString.Invariant($"left:{node.X}px;top:{node.Y}px");
    private CareerEventCardView ProjectNode(CareerContentNode node)
    {
        var authored = CurrentRound(node.Build(VisibleContent.ContentVersion, VisibleContent.RulesVersion));
        var frozen = formalWorkspace?.Selected is { } selected && selected.Summary.ActiveEventId == authored.Definition.Id
            ? selected.Series : null;
        var stage = formalWorkspace?.Selected?.Summary.ActiveEventId == authored.Definition.Id
            ? formalWorkspace.Selected.Series?.StageId : null;
        stage ??= authored.StageExecutions.IsDefaultOrEmpty ? null : authored.StageExecutions[0].StageId;
        var profile = frozen is not null ? CareerUiProjection.FrozenSeriesDispatch(frozen) : stage is { } stageId ? authored.DispatchFor(stageId) : node.Dispatch;
        if (frozen is null && profile is null && string.IsNullOrEmpty(ContentFiles.Error))
        {
            profile = RoundDispatch(authored);
        }
        if (profile?.ReviewedMapping.TrackAssetId != authored.Execution.TrackAssetId) profile = null;
        var mapping = profile is null ? authored.ResolveExecutionMapping()
            : authored.ForCar(profile.ReviewedMapping.CarAssetId).ResolveExecutionMapping(profile.ReviewedMapping);
        var card = CareerUiProjection.Project(formalWorkspace!, authored, mapping, qualifyingReadiness);
        return card with { HasUsableSave = HasUsableSaveFor(card) };
    }
    private void SelectContent(string id, StageId? roundId = null)
    {
        if (selectedContentId != id) { routeDrawing = false; routeFromId = ""; }
        selectedContentId = id;
        selectedRoundId = roundId;
        if (formalWorkspace is not null) careerCard = ProjectNode(VisibleContent.Events.Single(n => n.Id == id));
    }
    private void SelectMapNode(string id, StageId? roundId = null)
    {
        if (!editingPrerequisites) { SelectContent(id, roundId); return; }
        if (contentSaving || SessionUiBusy || EditorNode is not { } node || id == node.Id) return;
        var removing = node.Prerequisites.Contains(id);
        var prerequisites = removing ? node.Prerequisites.Where(p => p != id).ToArray() : [.. node.Prerequisites, id];
        var routes = node.ConnectionRoutes is null ? null : new Dictionary<string, CareerRouteCell[]>(node.ConnectionRoutes);
        if (removing) routes?.Remove(id);
        ChangeContentNode(node with { Prerequisites = prerequisites, ConnectionRoutes = routes is { Count: > 0 } ? routes : null });
    }
    private void TogglePrerequisiteEditing()
    {
        editingPrerequisites = !editingPrerequisites;
        routeDrawing = false;
    }
    [JSInvokable]
    public async Task ToggleContentEditor()
    {
        if (!EditorSupported) return;
        if (!editorOpen)
        {
            contentDraft = CareerContentStore.Clone(LiveContent);
            editorOpen = true; contentDirty = false; contentMessage = ContentFiles.Error;
            creatingFormal = false;
            await SetPage("map");
        }
        else
        {
            if (contentDirty && !await JS.InvokeAsync<bool>("confirm", Text.T("Discard unsaved content changes and exit the editor?", "放弃尚未保存的内容修改并退出编辑器？"))) return;
            editorOpen = false; contentDraft = null; contentDirty = false; routeDrawing = false; editingPrerequisites = false;
            if (!LiveContent.Events.Any(n => n.Id == selectedContentId)) selectedContentId = LiveContent.Events[0].Id;
            if (formalWorkspace is not null) SetFormalWorkspace(formalWorkspace);
        }
        await InvokeAsync(StateHasChanged);
    }
    [JSInvokable]
    public Task MoveContentNode(string id, double x, double y)
    {
        if (!EditorSupported || !editorOpen || contentSaving || editingPrerequisites) return Task.CompletedTask;
        var node = contentDraft!.Events.SingleOrDefault(n => n.Id == id);
        if (node is not null)
        {
            if (selectedContentId != id) { routeDrawing = false; routeFromId = ""; }
            selectedContentId = id;
            ChangeContentNode(node with { X = Math.Round(Math.Clamp(x, 0, 10000)), Y = Math.Round(Math.Clamp(y, 0, 10000)) });
        }
        return InvokeAsync(StateHasChanged);
    }
    private void ChangeContentNode(CareerContentNode node)
    {
        CareerContentPack candidate;
        try { candidate = contentDraft!.ReplaceNode(selectedContentId, node); }
        catch (Exception ex) { contentMessage = "Changes were not applied: " + ex.Message; return; }
        if (selectedContentId != node.Id.Trim()) { routeDrawing = false; routeFromId = ""; }
        selectedContentId = node.Id.Trim();
        contentDraft = candidate; contentDirty = true; contentMessage = "Unsaved changes";
    }
    private async Task DeleteContentNode()
    {
        if (contentSaving || SessionUiBusy || EditorNode is not { } node) return;
        CareerContentPack candidate;
        try { candidate = contentDraft!.DeleteNode(node.Id); }
        catch (Exception ex) { contentMessage = "Not deleted: " + ex.Message; return; }
        if (!await JS.InvokeAsync<bool>("confirm", Text.T("Delete node ‘{0}’ ({1})? This takes effect after saving JSON.", "删除节点“{0}” ({1})？保存 JSON 后生效。", node.Title, node.Id))) return;
        contentDraft = candidate; selectedContentId = candidate.Events[0].Id;
        routeDrawing = false; routeFromId = ""; contentDirty = true; contentMessage = "Node deleted from the draft; not yet saved";
    }
    private void AddContentNode()
    {
        var template = EditorNode ?? contentDraft!.Events[0];
        var id = "event-" + Guid.NewGuid().ToString("N")[..8];
        var firstRound = template.Type == EventType.Championship ? template.Rounds?.FirstOrDefault() : null;
        var node = template with { Id = id, Title = "New race", StageId = id + "-stage", StageTitle = "New race",
            X = Math.Min(template.X + 220, 10000), Y = template.Y, Notes = "",
            Prerequisites = [template.Id], ConnectionRoutes = null,
            Type = EventType.Single, Rounds = null,
            Venue = firstRound?.Venue ?? template.Venue,
            Execution = firstRound?.Execution ?? template.Execution,
            Dispatch = firstRound is null ? template.Dispatch : firstRound.Dispatch ?? template.Dispatch,
            Goals = (firstRound?.Goals ?? template.Goals).Select(g => CareerGoalDescription.WithPredicate(null,
                "goal-" + Guid.NewGuid().ToString("N"), g.Predicate)).ToArray() };
        contentDraft = contentDraft! with { Events = [.. contentDraft!.Events, node] };
        contentDirty = true; selectedContentId = id; routeDrawing = false; routeFromId = ""; contentMessage = "New node is not saved yet";
    }
    private void SelectRouteFrom(string id) { routeFromId = id; routeDrawing = false; }
    private void ToggleRouteDrawing() { if (SelectedRouteFrom.Length > 0) routeDrawing = !routeDrawing; }
    private void UpdateConnectionCells(CareerRouteCell[] cells)
    {
        if (!editorOpen || contentSaving || EditorNode is not { } node || SelectedRouteFrom.Length == 0) return;
        var routes = node.ConnectionRoutes is null ? new Dictionary<string, CareerRouteCell[]>() : new(node.ConnectionRoutes);
        if (cells.Length == 0) routes.Remove(SelectedRouteFrom);
        else routes[SelectedRouteFrom] = cells;
        ChangeContentNode(node with { ConnectionRoutes = routes.Count == 0 ? null : routes });
    }
    private CareerRouteCell[] CurrentConnectionCells => EditorNode?.ConnectionRoutes?.GetValueOrDefault(SelectedRouteFrom) ?? [];
    private void UndoConnectionCell() => UpdateConnectionCells(CurrentConnectionCells.SkipLast(1).ToArray());
    private void ClearConnectionCells() => UpdateConnectionCells([]);
    [JSInvokable]
    public Task AddConnectionCell(string from, string to, int column, int row)
    {
        if (!EditorSupported || !editorOpen || !routeDrawing || contentSaving || to != selectedContentId || from != SelectedRouteFrom)
            return Task.CompletedTask;
        var cell = new CareerRouteCell(column, row);
        if (CurrentConnectionCells.LastOrDefault() != cell) UpdateConnectionCells([.. CurrentConnectionCells, cell]);
        return InvokeAsync(StateHasChanged);
    }
    private async Task SaveContent()
    {
        if (!EditorSupported || contentSaving || SessionUiBusy) return;
        contentSaving = true;
        try
        {
            await CareerCoordinator.SaveContentAsync(contentDraft!);
            loadedContent = ContentFiles.Pack; contentDraft = CareerContentStore.Clone(loadedContent);
            contentDirty = false; contentMessage = "JSON saved. The career map and new races now use this configuration.";
            await ReloadFormalCareerWorkspaceAsync();
        }
        catch (Exception ex) { contentMessage = "Not saved: " + ex.Message; }
        finally { contentSaving = false; }
    }
    private async Task ReloadContent()
    {
        if (contentDirty && !await JS.InvokeAsync<bool>("confirm", Text.T("Discard unsaved changes and reload from the JSON file?", "放弃未保存修改，从 JSON 文件重新加载？"))) return;
        try
        {
            ContentFiles.Reload(); loadedContent = ContentFiles.Pack;
            contentDraft = CareerContentStore.Clone(loadedContent); contentDirty = false;
            routeDrawing = false; editingPrerequisites = false;
            if (!contentDraft.Events.Any(n => n.Id == selectedContentId)) selectedContentId = contentDraft.Events[0].Id;
            await ReloadFormalCareerWorkspaceAsync(); contentMessage = "Reloaded from disk.";
        }
        catch (Exception ex) { contentMessage = "Reload failed; current content was kept: " + ex.Message; }
    }
    private Task? editorInstallation;
    private Task AttachEditorShortcut() => !EditorSupported ? Task.CompletedTask : editorInstallation ??= InstallEditorShortcut();
    private async Task InstallEditorShortcut()
    {
        editorModule = await JS.InvokeAsync<IJSObjectReference>("import", "./content-editor.js");
        editorReference = DotNetObjectReference.Create(this);
        await editorModule.InvokeVoidAsync("install", editorReference);
    }
}
