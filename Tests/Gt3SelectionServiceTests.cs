#nullable enable

using System.Threading.Tasks;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class Gt3SelectionServiceTests
{
    private readonly Gt3SelectionService _service = new(new SyntheticOfflineGt3OwnershipProvider());

    [Fact]
    public async Task Selectable_cars_offline_are_only_ford()
    {
        var selectable = await _service.SelectableCarsAsync();

        var car = Assert.Single(selectable);
        Assert.Equal(Gt3Catalog.FordMustang, car.Id);
    }

    [Fact]
    public async Task Owned_ford_is_selectable()
    {
        Assert.True(await _service.IsSelectableAsync(Gt3Catalog.FordMustang));

        var car = await _service.RequireSelectableAsync(Gt3Catalog.FordMustang);
        Assert.Equal(Gt3Catalog.FordMustang, car.Id);
    }

    [Fact]
    public async Task Unowned_base_car_cannot_be_selected()
    {
        Assert.False(await _service.IsSelectableAsync(Gt3Catalog.MercedesAmg));

        var ex = await Assert.ThrowsAsync<Gt3SelectionException>(
            () => _service.RequireSelectableAsync(Gt3Catalog.MercedesAmg));
        Assert.Equal(Gt3SelectionError.NotOwned, ex.Error);
    }

    [Fact]
    public async Task Unowned_pack_car_cannot_be_selected()
    {
        var ex = await Assert.ThrowsAsync<Gt3SelectionException>(
            () => _service.RequireSelectableAsync(Gt3Catalog.BmwM4));
        Assert.Equal(Gt3SelectionError.NotOwned, ex.Error);
    }

    [Fact]
    public async Task Unknown_car_reports_unknown_not_not_owned()
    {
        var ex = await Assert.ThrowsAsync<Gt3SelectionException>(
            () => _service.RequireSelectableAsync(new Gt3CarId("nope")));
        Assert.Equal(Gt3SelectionError.UnknownCar, ex.Error);
    }
}
