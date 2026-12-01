#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace LMUPowerPack.Domain;

/// <summary>
/// Static official LMGT3 catalog (10 models) and its DLC mapping.
///
/// Sources: official Steam app details for the three 2024 packs
///   - 2024 Pack 3 = app id 3260810 (BMW M4 GT3, Ferrari 296 GT3, Chevrolet Corvette Z06 GT3.R)
///   - 2024 Pack 4 = app id 3260820 (Aston Martin Vantage GT3, Porsche 911 GT3 R)
///   - 2024 Pack 5 = app id 3511300 (Lexus RC F GT3, Lamborghini Huracán GT3 EVO2)
/// plus the official cars sitemap. Base-game cars (Ford Mustang LMGT3, Mercedes-AMG GT3,
/// McLaren 720S GT3 Evo) require no DLC. The 2024 Season Pass bundles Pack 3/4/5; its Steam app
/// id is not recorded here because it has not been verified — it is surfaced only as a display
/// alternative (<see cref="SeasonPassDisplayName"/> / <see cref="Gt3Car.IsInSeasonPass"/>).
///
/// Ids are stable internal keys, expressly not LMU vehicle ids (see <see cref="Gt3CarId"/>).
/// </summary>
public static class Gt3Catalog
{
    public const string SeasonPassDisplayName = "2024 Season Pass";

    public const string Pack3SteamAppId = "3260810";
    public const string Pack4SteamAppId = "3260820";
    public const string Pack5SteamAppId = "3511300";

    public const string Pack3Name = "2024 Pack 3";
    public const string Pack4Name = "2024 Pack 4";
    public const string Pack5Name = "2024 Pack 5";

    // Base game.
    public static readonly Gt3CarId FordMustang = new("ford-mustang-gt3");
    public static readonly Gt3CarId MercedesAmg = new("mercedes-amg-gt3");
    public static readonly Gt3CarId McLaren720s = new("mclaren-720s-gt3-evo");

    // 2024 Pack 3.
    public static readonly Gt3CarId BmwM4 = new("bmw-m4-gt3");
    public static readonly Gt3CarId Ferrari296 = new("ferrari-296-gt3");
    public static readonly Gt3CarId CorvetteZ06 = new("corvette-z06-gt3-r");

    // 2024 Pack 4.
    public static readonly Gt3CarId AstonVantage = new("aston-martin-vantage-gt3");
    public static readonly Gt3CarId Porsche911 = new("porsche-911-gt3-r");

    // 2024 Pack 5.
    public static readonly Gt3CarId LexusRcF = new("lexus-rc-f-gt3");
    public static readonly Gt3CarId LamborghiniHuracan = new("lamborghini-huracan-gt3-evo2");

    private static readonly IReadOnlyList<Gt3Car> _cars = Build();
    private static readonly IReadOnlyList<Gt3Car> _baseCars = _cars.Where(c => c.IsBase).ToList();
    private static readonly IReadOnlyDictionary<Gt3CarId, Gt3Car> _byId =
        _cars.ToDictionary(c => c.Id);

    /// <summary>All 10 models in catalog order (base first, then Pack 3/4/5).</summary>
    public static IReadOnlyList<Gt3Car> Cars => _cars;

    /// <summary>Base-game models only (no DLC required).</summary>
    public static IReadOnlyList<Gt3Car> BaseCars => _baseCars;

    /// <summary>Returns the catalog entry for the id, or null when unknown.</summary>
    public static Gt3Car? TryGet(Gt3CarId id) => _byId.TryGetValue(id, out var car) ? car : null;

    /// <summary>True when the id is a known GT3 car in the catalog.</summary>
    public static bool IsKnown(Gt3CarId id) => _byId.ContainsKey(id);

    private static IReadOnlyList<Gt3Car> Build() => new Gt3Car[]
    {
        // Base game (no DLC).
        new(FordMustang, "Ford Mustang LMGT3", Gt3CarSource.Base, null, null, Array.Empty<string>()),
        new(MercedesAmg, "Mercedes-AMG GT3", Gt3CarSource.Base, null, null, Array.Empty<string>()),
        new(McLaren720s, "McLaren 720S GT3 Evo", Gt3CarSource.Base, null, null, Array.Empty<string>()),

        // 2024 Pack 3 (3260810).
        // The M4 "Evo" is a variant of the same M4 GT3 model under the same Pack 3 — it is not
        // an independent catalog entry or LMU vehicle id.
        new(BmwM4, "BMW M4 GT3", Gt3CarSource.Pack3, Pack3SteamAppId, Pack3Name, new[] { "Evo" }),
        new(Ferrari296, "Ferrari 296 GT3", Gt3CarSource.Pack3, Pack3SteamAppId, Pack3Name, Array.Empty<string>()),
        new(CorvetteZ06, "Chevrolet Corvette Z06 GT3.R", Gt3CarSource.Pack3, Pack3SteamAppId, Pack3Name, Array.Empty<string>()),

        // 2024 Pack 4 (3260820).
        new(AstonVantage, "Aston Martin Vantage GT3", Gt3CarSource.Pack4, Pack4SteamAppId, Pack4Name, Array.Empty<string>()),
        new(Porsche911, "Porsche 911 GT3 R", Gt3CarSource.Pack4, Pack4SteamAppId, Pack4Name, Array.Empty<string>()),

        // 2024 Pack 5 (3511300).
        new(LexusRcF, "Lexus RC F GT3", Gt3CarSource.Pack5, Pack5SteamAppId, Pack5Name, Array.Empty<string>()),
        new(LamborghiniHuracan, "Lamborghini Huracán GT3 EVO2", Gt3CarSource.Pack5, Pack5SteamAppId, Pack5Name, Array.Empty<string>()),
    };
}
