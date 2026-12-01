#nullable enable

using System.Collections.Generic;
using System.Collections.Immutable;

namespace LMUPowerPack.Domain;

/// <summary>
/// What a career owns, split into five orthogonal categories.
/// A required category is satisfied only when the owned set is a superset of the required set.
/// </summary>
public sealed record Ownership(
    IReadOnlySet<string> Dlc,
    IReadOnlySet<string> Cars,
    IReadOnlySet<string> Tracks,
    IReadOnlySet<string> Seasons,
    IReadOnlySet<string> ContentLicenses)
{
    public static readonly Ownership Empty = Of();

    /// <summary>True when every required category is a subset of what this career owns.</summary>
    public bool Satisfies(OwnershipRequirements req) =>
        Dlc.IsSupersetOf(req.Dlc) &&
        Cars.IsSupersetOf(req.Cars) &&
        Tracks.IsSupersetOf(req.Tracks) &&
        Seasons.IsSupersetOf(req.Seasons) &&
        ContentLicenses.IsSupersetOf(req.ContentLicenses);

    public static Ownership Of(
        IEnumerable<string>? dlc = null,
        IEnumerable<string>? cars = null,
        IEnumerable<string>? tracks = null,
        IEnumerable<string>? seasons = null,
        IEnumerable<string>? licenses = null) =>
        new(ToSet(dlc), ToSet(cars), ToSet(tracks), ToSet(seasons), ToSet(licenses));

    private static IReadOnlySet<string> ToSet(IEnumerable<string>? values) =>
        values is null ? ImmutableHashSet<string>.Empty : values.ToImmutableHashSet();
}

/// <summary>
/// Required content for an event, split into the same five categories as <see cref="Ownership"/>.
/// </summary>
public sealed record OwnershipRequirements(
    IReadOnlySet<string> Dlc,
    IReadOnlySet<string> Cars,
    IReadOnlySet<string> Tracks,
    IReadOnlySet<string> Seasons,
    IReadOnlySet<string> ContentLicenses)
{
    public static readonly OwnershipRequirements None = Of();

    public static OwnershipRequirements Of(
        IEnumerable<string>? dlc = null,
        IEnumerable<string>? cars = null,
        IEnumerable<string>? tracks = null,
        IEnumerable<string>? seasons = null,
        IEnumerable<string>? licenses = null) =>
        new(ToSet(dlc), ToSet(cars), ToSet(tracks), ToSet(seasons), ToSet(licenses));

    private static IReadOnlySet<string> ToSet(IEnumerable<string>? values) =>
        values is null ? ImmutableHashSet<string>.Empty : values.ToImmutableHashSet();
}
