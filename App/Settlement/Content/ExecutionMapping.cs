using System.Collections.Immutable;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement.Content;

public enum ExecutionMappingStatus
{
    /// <summary>No explicit reviewed mapping was supplied; launch must not proceed.</summary>
    Unresolved,
    /// <summary>The explicit mapping exactly matches the frozen content and is non-blank.</summary>
    Ready,
    /// <summary>The explicit mapping was present but malformed or for different content.</summary>
    Blocked
}

public sealed record ExecutionMappingIssue(string Code, string Detail);

/// <summary>
/// Explicit reviewed predispatch mapping. TrackData, SceneDesc and the vehicle file must be supplied
/// by a reviewer for the local install; this record is an input, never inferred from a result,
/// display name or a guessed path.
/// </summary>
public sealed record ReviewedMapping(
    string TrackAssetId,
    string CarAssetId,
    string TrackData,
    string SceneDesc,
    string VehicleFile,
    string Provenance);

/// <summary>
/// Resolved predispatch mapping. <see cref="Layout"/> is exactly the value the future coordinator
/// can place on <c>OfficialExecutionControl.Layout</c>; when this is null/unresolved, launch is
/// blocked. It is a technical mapping, not ownership proof.
/// </summary>
public sealed record ExecutionMapping(
    ExecutionMappingStatus Status,
    string TrackAssetId,
    string CarAssetId,
    string? SceneDesc,
    string? VehicleFile,
    OfficialLayoutMapping? Layout,
    string? Provenance,
    ImmutableArray<ExecutionMappingIssue> Issues)
{
    public bool IsReady => Status == ExecutionMappingStatus.Ready && Layout is not null;
}

public interface IExecutionMappingResolver
{
    ExecutionMapping Resolve(EventContent content);
}

/// <summary>
/// Resolves only an explicitly injected reviewed mapping. No local metadata semantics have been
/// proven sufficient to derive TrackData/SceneDesc/vehicle file automatically, so the default is
/// <see cref="ExecutionMappingStatus.Unresolved"/> and launch is blocked. Isolated tests
/// may inject a reviewed mapping; that is mapping evidence, not manual ownership.
/// </summary>
public sealed class ExecutionMappingResolver(ReviewedMapping? reviewed = null)
    : IExecutionMappingResolver
{
    public ExecutionMapping Resolve(EventContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (reviewed is null)
            return Unresolved(content, "ReviewedMappingMissing",
                "No explicit reviewed TrackData/SceneDesc/vehicle-file mapping was supplied.");

        var issues = new List<ExecutionMappingIssue>();
        AddIfBlank(issues, reviewed.TrackAssetId, "TrackAssetIdMissing");
        AddIfBlank(issues, reviewed.CarAssetId, "CarAssetIdMissing");
        AddIfBlank(issues, reviewed.TrackData, "TrackDataMissing");
        AddIfBlank(issues, reviewed.SceneDesc, "SceneDescMissing");
        AddIfBlank(issues, reviewed.VehicleFile, "VehicleFileMissing");
        AddIfBlank(issues, reviewed.Provenance, "ProvenanceMissing");

        if (!string.IsNullOrWhiteSpace(reviewed.TrackAssetId)
            && !string.Equals(reviewed.TrackAssetId.Trim(), content.Execution.TrackAssetId,
                StringComparison.OrdinalIgnoreCase))
            issues.Add(new("TrackAssetMismatch",
                $"Reviewed track '{reviewed.TrackAssetId}' does not match the frozen track '{content.Execution.TrackAssetId}'."));
        if (!string.IsNullOrWhiteSpace(reviewed.CarAssetId)
            && !string.Equals(reviewed.CarAssetId.Trim(), content.Execution.CarAssetId,
                StringComparison.OrdinalIgnoreCase))
            issues.Add(new("CarAssetMismatch",
                $"Reviewed car '{reviewed.CarAssetId}' does not match the frozen car '{content.Execution.CarAssetId}'."));
        if (!string.IsNullOrWhiteSpace(reviewed.TrackData)
            && !Path.IsPathFullyQualified(reviewed.TrackData.Trim()))
            issues.Add(new("TrackDataNotFullyQualified",
                "Reviewed TrackData must be an exact fully qualified path, not a display name or relative guess."));
        if (!string.IsNullOrWhiteSpace(reviewed.VehicleFile)
            && !VehicleMatchesCar(reviewed.VehicleFile.Trim(), content.Execution.CarAssetId))
            issues.Add(new("VehicleFileMismatch",
                $"Reviewed vehicle file '{reviewed.VehicleFile}' does not identify frozen car '{content.Execution.CarAssetId}'."));

        if (issues.Count > 0)
            return new ExecutionMapping(
                ExecutionMappingStatus.Blocked, content.Execution.TrackAssetId,
                content.Execution.CarAssetId, reviewed.SceneDesc, reviewed.VehicleFile, null,
                reviewed.Provenance, issues.ToImmutableArray());

        var mapping = new OfficialLayoutMapping(
            content.Execution.Layout.LayoutKey,
            content.Execution.Layout.TurnCount,
            content.Execution.Layout.Source,
            content.Execution.Layout.RulesVersion,
            reviewed.TrackData.Trim(),
            content.Execution.TrackAssetId);
        return new ExecutionMapping(
            ExecutionMappingStatus.Ready, content.Execution.TrackAssetId,
            content.Execution.CarAssetId, reviewed.SceneDesc.Trim(), reviewed.VehicleFile.Trim(),
            mapping, reviewed.Provenance.Trim(), ImmutableArray<ExecutionMappingIssue>.Empty);
    }

    private static ExecutionMapping Unresolved(
        EventContent content, string code, string detail) => new(
        ExecutionMappingStatus.Unresolved,
        content.Execution.TrackAssetId,
        content.Execution.CarAssetId,
        null,
        null,
        null,
        null,
        [new ExecutionMappingIssue(code, detail)]);

    private static bool VehicleMatchesCar(string vehicleFile, string carAssetId)
    {
        if (string.Equals(vehicleFile, carAssetId, StringComparison.OrdinalIgnoreCase)) return true;
        var stem = Path.GetFileNameWithoutExtension(vehicleFile);
        return string.Equals(stem, carAssetId, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddIfBlank(
        List<ExecutionMappingIssue> issues, string? value, string code)
    {
        if (string.IsNullOrWhiteSpace(value))
            issues.Add(new ExecutionMappingIssue(code, $"{code} requires a non-blank explicit reviewed value."));
    }
}
