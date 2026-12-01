#nullable enable

using System.Collections.Generic;

namespace LMUPowerPack.Domain;

/// <summary>
/// Stable internal identifier for one GT3 car model.
///
/// IMPORTANT: this is an app-owned content key, deliberately NOT an LMU vehicle id. LMU's
/// internal vehicle ids are unverified at this stage; content config must reference cars by
/// these stable keys so a future, verified LMU mapping can be introduced without churning the
/// content schema. The catalog records Steam DLC app ids only as acquisition metadata, never as
/// an LMU vehicle id.
/// </summary>
public readonly record struct Gt3CarId(string Value);

/// <summary>
/// How a GT3 car is acquired in LMU. <see cref="Base"/> ships with the base game; the Pack
/// sources require a purchasable DLC pack (whose Steam app id is recorded on the car) or the
/// 2024 Season Pass, which bundles Pack 3/4/5.
///
/// This is an acquisition/display fact, not a claim that the player owns the entitlement.
/// </summary>
public enum Gt3CarSource
{
    Base = 0,

    /// <summary>2024 Pack 3 (Steam app id 3260810).</summary>
    Pack3 = 1,

    /// <summary>2024 Pack 4 (Steam app id 3260820).</summary>
    Pack4 = 2,

    /// <summary>2024 Pack 5 (Steam app id 3511300).</summary>
    Pack5 = 3
}

/// <summary>
/// One official LMGT3 car model in the static catalog.
/// </summary>
public sealed record Gt3Car(
    Gt3CarId Id,
    string DisplayName,
    Gt3CarSource Source,
    /// <summary>Steam app id of the DLC pack that unlocks this car, or null for base cars.</summary>
    string? SteamAppId,
    /// <summary>Human-readable DLC pack label, or null for base cars.</summary>
    string? PackName,
    /// <summary>
    /// Variant labels bundled under this single model entry. A variant is the SAME model and
    /// SAME DLC acquisition, never an independent catalog entry (or LMU vehicle id). For example
    /// the BMW M4 GT3 lists "Evo" as a variant: it is not a separate car.
    /// </summary>
    IReadOnlyList<string> Variants)
{
    /// <summary>True when the car ships with the base game (no DLC required).</summary>
    public bool IsBase => Source == Gt3CarSource.Base;

    /// <summary>True when the car is bundled in the 2024 Season Pass (i.e. not base).</summary>
    public bool IsInSeasonPass => Source != Gt3CarSource.Base;
}
