using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Practice;

/// <summary>
/// Caller-chosen duration and native car id. Other LMU settings come from the authored
/// execution profile; ownership is checked at start, not when picking a car.
/// </summary>
public sealed record PracticeSessionConfiguration(TimeSpan Length, string? CarAssetId = null, bool Solo = false,
    int? AiDifficulty = null);

public enum PracticeSessionRunStatus
{
    /// <summary>Refused before any LMU setup/dispatch effect.</summary>
    Blocked,

    /// <summary>Loaded at the monitor; results are checked only on the player's request.</summary>
    Loaded,

    /// <summary>The one-shot Practice finished; nothing was archived or settled.</summary>
    Completed,

    /// <summary>The coordinator could not complete the practice run.</summary>
    Failed
}

/// <summary>
/// Result of one explicit Practice start. <see cref="Run"/> is the real coordinator result, never a
/// placeholder: no result implies settlement, points, safety changes or a formal binding.
/// </summary>
public sealed record PracticeSessionRunResult(
    PracticeSessionRunStatus Status,
    string Reason,
    LmuRun? Run = null,
    LmuAvailabilitySnapshot? Availability = null,
    ExecutionMapping? Mapping = null);
