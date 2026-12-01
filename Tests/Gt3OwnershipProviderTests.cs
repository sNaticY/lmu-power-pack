#nullable enable

using System.Linq;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class Gt3OwnershipProviderTests
{
    private readonly IGt3OwnershipProvider _provider = new SyntheticOfflineGt3OwnershipProvider();

    [Fact]
    public async Task Offline_owns_only_ford_mustang()
    {
        var owned = await _provider.ResolveAsync();

        Assert.Equal(Gt3OwnershipSource.SyntheticOffline, owned.Source);
        Assert.False(owned.IsVerified);
        var ownedCar = Assert.Single(owned.OwnedCars);
        Assert.Equal(Gt3Catalog.FordMustang, ownedCar);
    }

    [Fact]
    public async Task Offline_treats_every_other_car_including_base_as_unowned()
    {
        var owned = await _provider.ResolveAsync();

        foreach (var car in Gt3Catalog.Cars.Where(c => c.Id != Gt3Catalog.FordMustang))
            Assert.False(owned.Owns(car.Id), $"{car.DisplayName} should be unowned offline.");

        // Explicitly: the other two base cars are also unowned offline.
        Assert.False(owned.Owns(Gt3Catalog.MercedesAmg));
        Assert.False(owned.Owns(Gt3Catalog.McLaren720s));
    }
}
