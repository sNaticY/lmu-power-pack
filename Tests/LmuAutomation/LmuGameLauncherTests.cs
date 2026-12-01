using System.IO;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

/// <summary>
/// Production launcher: the Steam URI and exe resolution are exercised, but Process.Start is never
/// invoked (LaunchAsync is only tested for its fail-closed validation paths).
/// </summary>
public sealed class LmuGameLauncherTests : IDisposable
{
    private readonly string _dir;

    public LmuGameLauncherTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lmu-launcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private readonly LmuGameLauncher _launcher = new();

    [Fact]
    public void SteamLaunchUriIsTheSteamApp()
    {
        Assert.Equal("steam://rungameid/2399420", _launcher.SteamLaunchUri);
    }

    [Fact]
    public void ResolvesTheExecutableWhenPresent()
    {
        var exe = Path.Combine(_dir, "LeMansUltimate.exe");
        File.WriteAllText(exe, "not-a-real-exe");

        Assert.Equal(exe, _launcher.ResolveExecutablePath(_dir));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectLaunchUsesGameFolderAndOnlyTheSelectedVrArgument(bool vr)
    {
        var exe = Path.Combine(_dir, "Le Mans Ultimate.exe");
        File.WriteAllText(exe, "not-a-real-exe");
        File.WriteAllText(Path.Combine(_dir, "start_protected_game.exe"), "not-a-real-exe");
        File.WriteAllText(Path.Combine(_dir, "LeMansUltimate.exe"), "legacy-name");

        var start = _launcher.CreateStartInfo(_dir, vr);

        Assert.Equal(exe, start.FileName);
        Assert.Equal(_dir, start.WorkingDirectory);
        Assert.False(start.UseShellExecute);
        Assert.Equal(vr ? new[] { "+VR" } : [], start.ArgumentList);
    }

    [Fact]
    public void ReturnsNullWhenNoExecutableIsPresent() =>
        Assert.Null(_launcher.ResolveExecutablePath(_dir));

    [Fact]
    public void ReturnsNullForAMissingDirectory() =>
        Assert.Null(_launcher.ResolveExecutablePath(Path.Combine(_dir, "does", "not", "exist")));

    [Fact]
    public async Task LaunchThrowsForAnUnconfiguredDirectory()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _launcher.LaunchAsync("  ", CancellationToken.None));
    }

    [Fact]
    public async Task LaunchThrowsForANonexistentDirectory()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _launcher.LaunchAsync(Path.Combine(_dir, "nope"), CancellationToken.None));
    }

    [Fact]
    public async Task LaunchThrowsForADirectoryWithoutARecognizedExecutable()
    {
        // A bare folder must not silently fall back to the Steam URI.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _launcher.LaunchAsync(_dir, CancellationToken.None));
        Assert.Contains("executable", ex.Message);
    }
}
