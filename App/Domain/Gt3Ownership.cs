#nullable enable

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace LMUPowerPack.Domain;

/// <summary>
/// Where a resolved GT3 ownership claim came from.
/// </summary>
public enum Gt3OwnershipSource
{
    /// <summary>
    /// Offline synthetic default. The app has not verified anything against the player's real
    /// LMU content; it assumes only the base Ford Mustang LMGT3 is owned and treats every other
    /// car (including the other two base cars) as unowned. This is never presented as a real
    /// entitlement.
    /// </summary>
    SyntheticOffline = 0,

    /// <summary>
    /// Reserved for a future, verified LMU REST integration. No such provider exists yet, and an
    /// implementation must not report this source unless the entitlement was actually verified.
    /// </summary>
    VerifiedLmu = 1
}

/// <summary>
/// A resolved set of owned GT3 cars plus where that claim came from.
/// </summary>
public sealed record Gt3Ownership(
    IReadOnlySet<Gt3CarId> OwnedCars,
    Gt3OwnershipSource Source)
{
    /// <summary>True only when the ownership was verified against LMU (not yet implemented).</summary>
    public bool IsVerified => Source == Gt3OwnershipSource.VerifiedLmu;

    public bool Owns(Gt3CarId id) => OwnedCars.Contains(id);

    public static Gt3Ownership Of(IEnumerable<Gt3CarId> owned, Gt3OwnershipSource source) =>
        new(owned.ToImmutableHashSet(), source);
}

/// <summary>
/// Resolves the set of owned GT3 cars. The contract is async so a future, verified LMU REST
/// integration can replace the default without changing call sites. Implementations must not
/// report <see cref="Gt3OwnershipSource.VerifiedLmu"/> unless the entitlement was actually
/// verified against LMU.
/// </summary>
public interface IGt3OwnershipProvider
{
    Task<Gt3Ownership> ResolveAsync(CancellationToken ct = default);
}

/// <summary>
/// Default offline provider: owns only the base Ford Mustang LMGT3 and treats every other car —
/// including the other two base cars — as unowned. This is an explicit, conservative synthetic
/// default, never a real entitlement, and is used until a verified LMU integration exists.
/// </summary>
public sealed class SyntheticOfflineGt3OwnershipProvider : IGt3OwnershipProvider
{
    public Task<Gt3Ownership> ResolveAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Gt3Ownership.Of(
            new[] { Gt3Catalog.FordMustang },
            Gt3OwnershipSource.SyntheticOffline));
    }
}
