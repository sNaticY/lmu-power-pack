using LMUPowerPack.App.Ui;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class LmuConnectionGateTests
{
    private static IReadOnlyList<LmuAsset> Assets(string id, bool owned = true) =>
        [new(id, id, [id], owned)];

    [Fact]
    public async Task Startup_disconnected_does_not_read_catalogs_or_allow_selection()
    {
        var catalogCalls = 0;
        var gate = new LmuConnectionGate(_ => Task.FromResult(false),
            _ => { catalogCalls++; return Task.FromResult(Assets("track")); },
            _ => { catalogCalls++; return Task.FromResult(Assets("car")); });
        Assert.False(gate.CanUseCatalog);
        await gate.CheckAsync();
        Assert.False(gate.CanUseCatalog);
        Assert.False(gate.State.Connected);
        Assert.Equal(0, catalogCalls);
    }

    [Fact]
    public async Task First_connection_loads_once_and_reconnect_reuses_cache_until_app_restart()
    {
        var running = false;
        var owned = false;
        var tracks = 0;
        var cars = 0;
        var gate = new LmuConnectionGate(_ => Task.FromResult(running),
            _ => { tracks++; return Task.FromResult(Assets("track", owned)); },
            _ => { cars++; return Task.FromResult(Assets("car", owned)); });
        await gate.CheckAsync();
        running = true;
        await gate.CheckAsync();
        Assert.True(gate.CanUseCatalog);
        Assert.False(Assert.Single(gate.State.Cars).Owned);
        await gate.CheckAsync();
        Assert.Equal(1, tracks);
        running = false;
        await gate.CheckAsync();
        Assert.False(gate.CanUseCatalog);
        owned = true; running = true;
        await gate.CheckAsync();
        Assert.True(gate.CanUseCatalog);
        Assert.False(Assert.Single(gate.State.Cars).Owned); // new DLC appears on the next app startup
        Assert.Equal(1, tracks);
        Assert.Equal(1, cars);
        var restarted = new LmuConnectionGate(_ => Task.FromResult(running),
            _ => { tracks++; return Task.FromResult(Assets("track", owned)); },
            _ => { cars++; return Task.FromResult(Assets("car", owned)); });
        Assert.Empty(restarted.State.Cars);
        await restarted.CheckAsync();
        Assert.True(Assert.Single(restarted.State.Cars).Owned);
        Assert.Equal(2, tracks);
        Assert.Equal(2, cars);
    }

    [Fact]
    public async Task Inflight_or_failed_refresh_never_reuses_the_previous_success_as_permission()
    {
        var fail = false;
        var pending = new TaskCompletionSource<IReadOnlyList<LmuAsset>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new LmuConnectionGate(_ => Task.FromResult(true),
            _ => fail ? pending.Task : Task.FromResult(Assets("track")),
            _ => Task.FromResult(Assets("car")));
        await gate.CheckAsync();
        fail = true;
        var refresh = gate.CheckAsync(refreshCatalog: true);
        Assert.True(gate.State.Refreshing);
        Assert.False(gate.CanUseCatalog);
        pending.SetException(new IOException("offline catalog failure"));
        await refresh;
        Assert.False(gate.CanUseCatalog);
        Assert.True(gate.State.Connected);
        Assert.Equal("car", Assert.Single(gate.State.Cars).Id); // display only; no saved preference is modified
        Assert.Contains("offline catalog failure", gate.State.Message);
        fail = false;
        await gate.CheckAsync();
        Assert.True(gate.CanUseCatalog);
    }

    [Fact]
    public async Task Cancellation_invalidates_and_awaits_refresh_without_publishing_late_success()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new LmuConnectionGate(_ => Task.FromResult(true), async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Assets("track");
        }, _ => Task.FromResult(Assets("car")));
        var check = gate.CheckAsync(ct: cts.Token);
        await entered.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.False(gate.CanUseCatalog);
        Assert.False(gate.State.Refreshing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_and_duplicate_catalogs_fail_closed(bool duplicate)
    {
        IReadOnlyList<LmuAsset> invalid = duplicate ? [.. Assets("track"), .. Assets("track", false)] : [];
        var gate = new LmuConnectionGate(_ => Task.FromResult(true),
            _ => Task.FromResult(invalid), _ => Task.FromResult(Assets("car")));
        await gate.CheckAsync();
        Assert.False(gate.CanUseCatalog);
    }

    [Fact]
    public async Task Multiple_callers_are_serialized_and_each_app_instance_starts_unverified()
    {
        var probes = 0;
        var gate = new LmuConnectionGate(async ct =>
        {
            Assert.Equal(1, Interlocked.Increment(ref probes));
            await Task.Yield();
            Interlocked.Decrement(ref probes);
            return true;
        }, _ => Task.FromResult(Assets("track")), _ => Task.FromResult(Assets("car")));
        gate.Changed += (_, _) => throw new InvalidOperationException("detached view");
        await Task.WhenAll(gate.CheckAsync(), gate.CheckAsync(), gate.CheckAsync());
        Assert.True(gate.CanUseCatalog);
        var restarted = new LmuConnectionGate(_ => Task.FromResult(false),
            _ => Task.FromResult(Assets("track")), _ => Task.FromResult(Assets("car")));
        Assert.False(restarted.CanUseCatalog);
        Assert.Empty(restarted.State.Cars);
    }
}
