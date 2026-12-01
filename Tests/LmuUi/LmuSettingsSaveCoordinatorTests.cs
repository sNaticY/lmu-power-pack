using LMUPowerPack.App.Ui;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class LmuSettingsSaveCoordinatorTests
{
    [Fact]
    public async Task DelayedMainSaveBlocksAssetBuildAndPersist()
    {
        var gate = new LmuSettingsSaveCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new List<LmuSettings>();

        var mainSave = gate.SaveAsync(
            () => Settings() with { AiDifficulty = 95 },
            async settings =>
            {
                entered.TrySetResult();
                await release.Task;
                persisted.Add(settings);
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(gate.IsSaving);

        var assetBuildCalls = 0;
        var assetSave = gate.SaveAsync(
            () =>
            {
                assetBuildCalls++;
                return Settings() with { TrackAssetId = "track-new" };
            },
            _ => Task.CompletedTask);

        Assert.False(await assetSave);
        Assert.Equal(0, assetBuildCalls);

        release.TrySetResult();
        Assert.True(await mainSave.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(gate.IsSaving);
        Assert.Single(persisted);
        Assert.Equal(95d, persisted[0].AiDifficulty);
    }

    [Fact]
    public async Task QuickTrackThenCarSelectionIsSerializedAndUsesLatestSavedSnapshot()
    {
        var gate = new LmuSettingsSaveCoordinator();
        var latestSaved = Settings() with { AiDifficulty = 90 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LmuSettings? firstBuilt = null;

        var first = gate.SaveAsync(
            () => firstBuilt = LmuSettingsSaveCoordinator.ApplyAssetSelection(latestSaved, new LmuAssetSelection(true, "track-new")),
            async _ =>
            {
                entered.TrySetResult();
                await release.Task;
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var quickBuildCalls = 0;
        var quickCar = gate.SaveAsync(
            () =>
            {
                quickBuildCalls++;
                return LmuSettingsSaveCoordinator.ApplyAssetSelection(latestSaved, new LmuAssetSelection(false, "car-new"));
            },
            _ => Task.CompletedTask);

        Assert.False(await quickCar);
        Assert.Equal(0, quickBuildCalls);

        release.TrySetResult();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        latestSaved = firstBuilt!;

        Assert.True(await gate.SaveAsync(
            () => latestSaved = LmuSettingsSaveCoordinator.ApplyAssetSelection(latestSaved, new LmuAssetSelection(false, "car-new")),
            _ => Task.CompletedTask));

        Assert.Equal("track-new", latestSaved.TrackAssetId);
        Assert.Equal("car-new", latestSaved.CarAssetId);
        Assert.Equal(90d, latestSaved.AiDifficulty);
    }

    [Fact]
    public void AssetSelectionUsesLatestSavedValuesAndIgnoresUnsavedFormEdits()
    {
        var latestSaved = Settings() with { AiDifficulty = 90 };
        var unsavedForm = latestSaved with { AiDifficulty = 95, TrackAssetId = "form-track" };

        var updated = LmuSettingsSaveCoordinator.ApplyAssetSelection(
            latestSaved,
            new LmuAssetSelection(true, "track-new"));

        Assert.Equal("track-new", updated.TrackAssetId);
        Assert.Equal("car-old", updated.CarAssetId);
        Assert.Equal(90d, updated.AiDifficulty);
        Assert.NotEqual(unsavedForm.AiDifficulty, updated.AiDifficulty);
    }

    [Fact]
    public async Task FailedSaveReleasesGateForNextAttempt()
    {
        var gate = new LmuSettingsSaveCoordinator();

        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.SaveAsync(
            Settings,
            _ => Task.FromException(new InvalidOperationException("offline test failure"))));

        Assert.False(gate.IsSaving);
        Assert.True(await gate.SaveAsync(Settings, _ => Task.CompletedTask));
    }

    private static LmuSettings Settings() => LmuSettings.Default(1) with
    {
        TrackAssetId = "track-old",
        CarAssetId = "car-old",
        GridFilterNames = ["GT3"],
    };
}
