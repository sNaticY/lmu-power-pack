using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.Settlement;

/// <summary>Pre-race preparation only. No LMU writes, no awards and no automatic startup reload.</summary>
public sealed class OfficialEntryService(OfficialCareerStore store, ContentCatalog catalog, Func<DateTime>? utcNow = null)
{
    public Task<OfficialEntryResult> BeginAsync(CareerId careerId, EventId eventId,
        IReadOnlyList<SessionKind> sessions, string rulesVersion, long expectedRevision,
        CancellationToken ct = default)
    {
        if (sessions is null || sessions.Count == 0 || sessions.Distinct().Count() != sessions.Count
            || sessions.Any(s => s is not (SessionKind.Qualifying or SessionKind.Race))
            || string.IsNullOrWhiteSpace(rulesVersion))
            return Task.FromResult<OfficialEntryResult>(new OfficialEntryResult.Invalid("Explicit scoring sessions and a rules version are required."));
        // Snapshot caller-owned input before waiting for the writer lock.
        var requested = sessions.ToImmutableArray();
        return store.MutateAsync<OfficialEntryResult>(careerId, expectedRevision, (current, all) =>
        {
            var ev = catalog.TryGet(eventId);
            if (ev is null || ev.Type != EventType.Single || ev.Stages.Count != 1)
                return (current, new OfficialEntryResult.Invalid("Only single-stage single events are supported; championships remain disabled."));
            var frozen = FrozenOfficialEvent.Capture(ev, rulesVersion);
            // Evaluate exactly the copied definition, not catalog lists a caller could mutate later.
            var entryEvent = ev with
            {
                Prerequisites = frozen.Prerequisites,
                Ownership = OwnershipRequirements.Of(frozen.Ownership.Dlc, frozen.Ownership.Cars,
                    frozen.Ownership.Tracks, frozen.Ownership.Seasons, frozen.Ownership.ContentLicenses),
                Stages = frozen.Stages.Select(s => new StageDefinition(s.Id, s.Title, s.Goals) { RaceInfo = s.RaceInfo }).ToImmutableArray(),
                OverallGoals = frozen.OverallGoals
            };
            var progress = new OfficialCareerProgress(current, catalog);
            switch (AttemptGate.TryEnterAcrossCareers(current.Career, all.Select(s => s.Career).ToArray(),
                entryEvent, progress.EarnedStars, progress.CompletedEvents()))
            {
                case CrossSlotEntryResult.Entered entered:
                    var now = (utcNow ?? (() => DateTime.UtcNow))();
                    if (now.Kind != DateTimeKind.Utc)
                        return (current, new OfficialEntryResult.Invalid("Binding time must be UTC."));
                    var binding = new OfficialAttemptBinding(careerId, eventId, entered.Attempt.Id, frozen.Stages[0].Id,
                        OfficialEntryIntent.LoadWeekend, now, frozen, OfficialCareerStore.ContentFingerprint(frozen),
                        requested.Select(kind => new OfficialSessionBinding(new SessionId(Guid.NewGuid().ToString("N")), kind)).ToImmutableArray());
                    return (current with { Career = entered.Career, ActiveBinding = binding, Revision = checked(current.Revision + 1) },
                        new OfficialEntryResult.Bound(binding));
                case CrossSlotEntryResult.Busy busy:
                    return (current, new OfficialEntryResult.Busy(busy.OwnerCareerId, busy.Existing.Id));
                case CrossSlotEntryResult.Locked locked:
                    return (current, new OfficialEntryResult.Locked(locked.Reasons));
                case CrossSlotEntryResult.Invalid invalid:
                    return (current, new OfficialEntryResult.Invalid(invalid.Reason));
                default: throw new InvalidOperationException("Unknown entry result.");
            }
        }, ct);
    }
}
