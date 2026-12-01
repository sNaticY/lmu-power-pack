using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialCareerCoordinator
{
    private IOfficialEventContentSource? EventContentSource => _content as IOfficialEventContentSource;
    private EventContent? DefaultContent => EventContentSource?.First;
    private EventContent? ContentFor(EventId id) => EventContentSource?.Find(id);

    // Only authored or explicitly bound machine mapping is used. No unbound profile is adopted.
    public DispatchProfile? DispatchProfileFor(EventId id) => ResolveDispatchProfile(id, null);

    /// <summary>Round-exact mapping; a series may author a different exact mapping per round.</summary>
    public DispatchProfile? DispatchProfileFor(EventId id, StageId stageId) =>
        ResolveDispatchProfile(id, stageId);

    private DispatchProfile? ResolveDispatchProfile(EventId id, StageId? stageId)
    {
        if (EventContentSource is CareerContentStore store)
        {
            if (stageId is { } stage && store.DispatchFor(id, stage) is { } round) return round;
            if (store.DispatchFor(id) is { } specific) return specific;
        }
        // An explicit reviewed profile is reusable only for the exact same track. It is machine
        // mapping, not authored content; no event, track or session is invented from it.
        if (ContentFor(id) is not { } content || _profile?.Current is not { } profile
            || !string.Equals(profile.ReviewedMapping.TrackAssetId, content.Execution.TrackAssetId,
                StringComparison.Ordinal))
            return null;
        return profile;
    }

    public async Task SaveContentAsync(CareerContentPack pack, CancellationToken ct = default)
    {
        await _configurationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_content is not CareerContentStore store) throw new InvalidOperationException("Content editor is unavailable in fixture mode.");
            var careers = await _careers.LoadAllAsync(ct).ConfigureAwait(false);
            var currentPack = store.Pack;
            var activeEvents = careers.Where(c => c.Career.ActiveAttempt is not null)
                .Select(c => c.Career.ActiveAttempt!.EventId).ToHashSet();
            foreach (var id in activeEvents)
            {
                var current = currentPack.Events.SingleOrDefault(n => n.Id == id.Value);
                var edited = pack.Events.SingleOrDefault(n => n.Id == id.Value);
                if (current is null || edited is null ||
                    OfficialCareerStore.PayloadFingerprint(WithoutPresentation(current)) !=
                    OfficialCareerStore.PayloadFingerprint(WithoutPresentation(edited)))
                    throw new InvalidOperationException("The active event's race settings and goals cannot be changed until the attempt is closed. Other events and map layout can still be saved.");
            }
            var recorded = careers.SelectMany(c => c.Career.Results.Keys.Concat(c.Career.Participation.Keys)
                .Concat(currentPack.Events.Where(n => n.Build(currentPack.ContentVersion, currentPack.RulesVersion)
                    .Definition.AllGoals.Any(g => c.Career.ClaimedGoals.Contains(g.Id))).Select(n => new EventId(n.Id))))
                .Concat(activeEvents)
                .ToHashSet();
            store.SaveDraft(pack, recorded);
        }
        finally { _configurationGate.Release(); }
    }

    private static CareerContentNode WithoutPresentation(CareerContentNode node) => node with
    {
        X = 0, Y = 0, Notes = "", Description = null, DescriptionZh = null, Logo = null, ConnectionRoutes = null
    };
}
