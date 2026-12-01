using LMUPowerPack.App.Ui.Practice;
using Xunit;

namespace LMUPowerPack.Tests.Ui.Practice;

public sealed class PracticeOperationLifetimeTests
{
    [Fact]
    public void CancelAfterDisposeIsSafeAndReportsTeardown()
    {
        var lifetime = new PracticeOperationLifetime(CancellationToken.None);
        lifetime.Dispose();

        Assert.False(lifetime.TryCancel());
        lifetime.Dispose(); // idempotent, must not touch a disposed source
    }

    [Fact]
    public async Task DisposeDefersUntilAnInFlightCancellationCallbackFinishes()
    {
        var lifetime = new PracticeOperationLifetime(CancellationToken.None);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.Token.Register(() =>
        {
            callbackEntered.TrySetResult();
            releaseCallback.Task.GetAwaiter().GetResult();
        });

        var cancel = Task.Run(() => lifetime.TryCancel());
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Run(lifetime.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(lifetime.TryCancel(), "No new cancel may enter once teardown is requested.");

        releaseCallback.TrySetResult();
        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(5)));
        lifetime.Dispose(); // actual source dispose was deferred until the cancel lease released
    }

    [Fact]
    public async Task CancelRacingDisposeNeverThrowsObjectDisposed()
    {
        // The old service exposed the CTS and called Cancel after releasing its lock. This loop
        // exercises the same ownership transition through the synchronized lifetime.
        for (var iteration = 0; iteration < 200; iteration++)
        {
            var lifetime = new PracticeOperationLifetime(CancellationToken.None);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancel = Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                lifetime.TryCancel();
            });
            start.TrySetResult();
            lifetime.Dispose();
            await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            lifetime.Dispose();
        }
    }
}
