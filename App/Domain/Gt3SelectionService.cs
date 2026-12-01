#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LMUPowerPack.Domain;

/// <summary>Class of selection failure reported by <see cref="Gt3SelectionException"/>.</summary>
public enum Gt3SelectionError
{
    /// <summary>The id is not a known GT3 car in the catalog.</summary>
    UnknownCar,

    /// <summary>The car is known but the current ownership does not own it.</summary>
    NotOwned
}

/// <summary>Raised when a GT3 car cannot be selected.</summary>
public sealed class Gt3SelectionException : Exception
{
    public Gt3SelectionError Error { get; }

    public Gt3SelectionException(Gt3SelectionError error, string message)
        : base(message) => Error = error;
}

/// <summary>
/// Applies the "select only cars you own" rule over the catalog and the active ownership.
/// The ownership source is swappable; the default offline provider owns only the Ford Mustang,
/// so only that car is selectable until a verified LMU integration exists. This service is pure:
/// it performs no IO and persists nothing, so persistence of the chosen id is the caller's
/// concern (see the GT3 selection store in the Persistence layer).
/// </summary>
public sealed class Gt3SelectionService
{
    private readonly IGt3OwnershipProvider _provider;

    public Gt3SelectionService(IGt3OwnershipProvider provider) => _provider = provider;

    /// <summary>Catalog cars the active ownership reports as owned, in catalog order.</summary>
    public async Task<IReadOnlyList<Gt3Car>> SelectableCarsAsync(CancellationToken ct = default)
    {
        var owned = await _provider.ResolveAsync(ct).ConfigureAwait(false);
        return Gt3Catalog.Cars.Where(c => owned.Owns(c.Id)).ToList();
    }

    /// <summary>True when the car is known and owned.</summary>
    public async Task<bool> IsSelectableAsync(Gt3CarId id, CancellationToken ct = default)
    {
        var owned = await _provider.ResolveAsync(ct).ConfigureAwait(false);
        return Gt3Catalog.IsKnown(id) && owned.Owns(id);
    }

    /// <summary>
    /// Validates the car is known and owned, returning it, or throws
    /// <see cref="Gt3SelectionException"/> with <see cref="Gt3SelectionError.UnknownCar"/> /
    /// <see cref="Gt3SelectionError.NotOwned"/>.
    /// </summary>
    public async Task<Gt3Car> RequireSelectableAsync(Gt3CarId id, CancellationToken ct = default)
    {
        var owned = await _provider.ResolveAsync(ct).ConfigureAwait(false);
        var car = Gt3Catalog.TryGet(id);
        if (car is null)
            throw new Gt3SelectionException(Gt3SelectionError.UnknownCar,
                $"'{id.Value}' is not a known GT3 car.");
        if (!owned.Owns(id))
            throw new Gt3SelectionException(Gt3SelectionError.NotOwned,
                $"'{id.Value}' is not owned.");
        return car;
    }
}
