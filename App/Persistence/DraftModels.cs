#nullable enable

using System;
using System.Collections.Generic;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Where a career's initial AI strength came from. The v1 snapshot is an OFFLINE DRAFT: it
/// supports only <see cref="Manual"/> (the player typed a value in the 75..100 range). A rating
/// session is a future, formally-settled source and is intentionally absent here, so a snapshot
/// that tries to record one fails to deserialize and is rejected rather than being silently
/// treated as a manual value.
/// </summary>
public enum AiStrengthSource
{
    Manual = 0
}

/// <summary>
/// One durable career slot in the offline draft snapshot.
///
/// v1 is draft-only: <see cref="LicenseGrade"/> is always <see cref="LicenseGrade.R"/>,
/// <see cref="LicenseScore"/> is always the initial <c>2.5</c>, and <see cref="Source"/> is always
/// <see cref="AiStrengthSource.Manual"/>. No official claims, results, sessions, or ownership are
/// persisted; a snapshot carrying any such field is rejected on load.
/// </summary>
public sealed record DraftCareer
{
    public required CareerId CareerId { get; init; }

    /// <summary>Player-facing slot name. Stored trimmed and length-limited.</summary>
    public required string Name { get; init; }

    /// <summary>Initial AI strength in the 75..100 manual range.</summary>
    public required int InitialAiStrength { get; init; }

    public required LicenseGrade LicenseGrade { get; init; }

    /// <summary>License score within the current grade. Always the initial 2.5 in the v1 draft.</summary>
    public decimal LicenseScore { get; init; } = 2.5m;

    public required AiStrengthSource Source { get; init; }
}

/// <summary>
/// The complete offline draft snapshot persisted as one versioned JSON file. Every slot and the
/// selected career live in this single file — slots/selection are never split across files.
/// </summary>
public sealed record DraftWorkspace
{
    public int SchemaVersion { get; init; }

    /// <summary>All career slots. Non-null in any valid snapshot.</summary>
    public IReadOnlyList<DraftCareer>? Slots { get; init; }

    /// <summary>The <see cref="CareerId.Value"/> of the selected slot, or null when none.</summary>
    public string? SelectedId { get; init; }

    public static DraftWorkspace Empty(int schemaVersion) => new()
    {
        SchemaVersion = schemaVersion,
        Slots = Array.Empty<DraftCareer>(),
        SelectedId = null
    };
}
