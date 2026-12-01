using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.Settlement.Content;

public enum ContentAssetKind
{
    Season,
    Track,
    Car
}

/// <summary>
/// One exact native identity with the evidence that established it. There is no display-name
/// resolver here: an unevidenced id must not be filled in and the content must fail closed instead.
/// </summary>
public sealed record ContentAssetEvidence(
    ContentAssetKind Kind,
    string NativeId,
    string DisplayName,
    string EvidenceReference);

public sealed record ContentProvenance(
    string ProductAuthorization,
    ImmutableArray<ContentAssetEvidence> Assets,
    ImmutableArray<string> References,
    ImmutableArray<string> KnownUnknowns);

/// <summary>One authored series round's frozen execution and optional machine mapping.</summary>
public sealed record StageExecution(
    StageId StageId,
    ExecutionProfile Execution,
    DispatchProfile? Dispatch = null);

/// <summary>
/// Frozen authored definition plus its exact execution profile. It does not activate production DI,
/// ownership or settlement; the future coordinator still has to verify LIVE LMU availability at
/// enrollment and again immediately before dispatch.
/// </summary>
public sealed record EventContent(    string ContentVersion,
    string RulesVersion,
    EventDefinition Definition,
    FrozenOfficialEvent Frozen,
    ExecutionProfile Execution,
    ContentProvenance Provenance,
    ContentCatalog Catalog)
{
    /// <summary>
    /// Per-round frozen execution profiles for a series. Empty for single-stage content, whose
    /// <see cref="Execution"/> is the only profile. Populated at content build time so a bound round
    /// never depends on the current catalog for its track, layout or machine mapping.
    /// </summary>
    public ImmutableArray<StageExecution> StageExecutions { get; init; } = [];

    /// <summary>The round execution for an authored stage, or the event-level profile.</summary>
    public ExecutionProfile ExecutionFor(StageId stageId) =>
        StageExecutions.IsDefaultOrEmpty
            ? Execution
            : StageExecutions.FirstOrDefault(entry => entry.StageId == stageId)?.Execution ?? Execution;

    public DispatchProfile? DispatchFor(StageId stageId) =>
        StageExecutions.IsDefaultOrEmpty
            ? null
            : StageExecutions.FirstOrDefault(entry => entry.StageId == stageId)?.Dispatch;

    /// <summary>Content narrowed to one round's execution; single content is returned unchanged.</summary>
    public EventContent ForStage(StageId stageId)
    {
        if (StageExecutions.IsDefaultOrEmpty) return this;
        var entry = StageExecutions.FirstOrDefault(candidate => candidate.StageId == stageId);
        return entry is null ? this : this with { Execution = entry.Execution };
    }

    /// <summary>Typed request with no owned flag; the availability verifier is the only proof source.</summary>
    public LmuAvailabilityRequest CreateAvailabilityRequest(Guid requestId, string? expectedCarClass = null) => new(
        requestId, Execution.Season, Execution.TrackAssetId, Execution.CarAssetId, expectedCarClass);

    /// <summary>The event admits a season/class; each attempt freezes its chosen native vehicle.</summary>
    public EventContent ForCar(string carAssetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(carAssetId);
        var definition = Definition with
        {
            Ownership = Definition.Ownership with { Cars = ImmutableHashSet.Create(StringComparer.Ordinal, carAssetId) }
        };
        return this with
        {
            Definition = definition,
            Frozen = FrozenOfficialEvent.Capture(definition, RulesVersion),
            Execution = Execution with { CarAssetId = carAssetId },
            StageExecutions = StageExecutions.IsDefault
                ? []
                : StageExecutions.Select(entry => entry with
                {
                    Execution = entry.Execution with { CarAssetId = carAssetId }
                }).ToImmutableArray(),
            Catalog = new ContentCatalog([definition])
        };
    }

    /// <summary>
    /// Resolves an explicit reviewed mapping; null yields the unresolved state that blocks launch.
    /// </summary>
    public ExecutionMapping ResolveExecutionMapping(
        ReviewedMapping? reviewed = null) =>
        new ExecutionMappingResolver(reviewed).Resolve(this);
}
