using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.Settlement;

/// <summary>
/// Availability of authored official content. Production ships no authored events, assets or
/// scoring rules, so the authoritative source stays unconfigured and no official attempt can be
/// created from draft or synthetic content.
/// </summary>
public sealed record OfficialContentAvailability(
    bool IsConfigured,
    bool IsIntegrationFixture,
    string Reason,
    ContentCatalog Catalog)
{
    public IReadOnlyList<EventDefinition> Events => Catalog.Events;
}

/// <summary>Caller-visible content gate; it never invents events to make the UI look complete.</summary>
public interface IOfficialContentSource
{
    OfficialContentAvailability Resolve();
}

/// <summary>
/// Authored event content in its frozen execution form. A source that only exposes a catalog cannot
/// launch or settle an event; the coordinator fails closed instead of inventing a default event.
/// </summary>
public interface IOfficialEventContentSource : IOfficialContentSource
{
    EventContent? Find(EventId id);
    EventContent? First { get; }
}

public sealed class UnconfiguredOfficialContentSource : IOfficialEventContentSource
{
    public const string ReasonText =
        "Official content not configured: no authored events, tracks, cars or scoring rules are published. "
        + "Draft-map and synthetic fixture content cannot authorize an official attempt.";

    private static readonly ContentCatalog Empty = new(Array.Empty<EventDefinition>());

    public OfficialContentAvailability Resolve() => new(false, false, ReasonText, Empty);
    public EventContent? Find(EventId id) => null;
    public EventContent? First => null;
}

/// <summary>
/// Explicit development/integration fixture. Only constructed when the documented environment
/// switch is set; the UI must show the fixture banner and the fixture never awards anything.
/// </summary>
internal sealed class IntegrationFixtureContentSource(ContentCatalog catalog) : IOfficialEventContentSource
{
    public const string ReasonText = "INTEGRATION FIXTURE · NOT OFFICIAL CONTENT · D DISABLED";

    public OfficialContentAvailability Resolve() => new(true, true, ReasonText, catalog);
    public EventContent? Find(EventId id) => null;
    public EventContent? First => null;
}
