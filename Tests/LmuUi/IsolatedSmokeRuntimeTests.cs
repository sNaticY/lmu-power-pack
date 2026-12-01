using LMUPowerPack.App.Ui;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuUi;

public sealed class IsolatedSmokeRuntimeTests
{
    [Fact]
    public void No_explicit_flag_or_environment_leaves_normal_behavior_unchanged()
    {
        var previous = Environment.GetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, null);
            Assert.True(IsolatedSmokeRuntime.TryCreate([], out var runtime, out var error));
            Assert.Null(runtime);
            Assert.Null(error);
        }
        finally
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, previous);
        }
    }

    [Fact]
    public void Explicit_root_under_approved_temp_opencode_routes_every_persistence_and_webview_path()
    {
        var root = NewRoot();
        try
        {
            Assert.True(IsolatedSmokeRuntime.TryCreate(
                [IsolatedSmokeRuntime.ArgumentName, root], out var runtime, out var error));
            Assert.Null(error);
            Assert.NotNull(runtime);
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            Assert.Equal(normalized, runtime!.Root);
            foreach (var path in new[]
                     {
                         runtime.DraftDirectory, runtime.Gt3SelectionDirectory, runtime.SettingsDirectory,
                         runtime.RunDirectory, runtime.EvidenceDirectory, runtime.OfficialDirectory,
                         runtime.FixtureDirectory, runtime.WebView2UserDataFolder
                     })
                Assert.StartsWith(normalized + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LMUPowerPack", runtime.Root, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(runtime.WebView2UserDataFolder,
                runtime.EnvironmentVariables[IsolatedSmokeRuntime.WebView2UserDataVariable]);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public void Explicit_environment_root_is_accepted_and_prepare_sets_only_supported_webview_variable()
    {
        var root = NewRoot();
        var previousEnv = Environment.GetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName);
        var previousWebView = Environment.GetEnvironmentVariable(IsolatedSmokeRuntime.WebView2UserDataVariable);
        try
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, root);
            Assert.True(IsolatedSmokeRuntime.TryCreate([], out var runtime, out var error));
            Assert.Null(error);
            runtime!.Prepare();
            Assert.Equal(runtime.WebView2UserDataFolder,
                Environment.GetEnvironmentVariable(IsolatedSmokeRuntime.WebView2UserDataVariable));
            Assert.True(Directory.Exists(runtime.OfficialDirectory));
            Assert.True(Directory.Exists(runtime.WebView2UserDataFolder));
        }
        finally
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, previousEnv);
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.WebView2UserDataVariable, previousWebView);
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("relative-smoke-root")]
    [InlineData("outside")]
    [InlineData("escape")]
    [InlineData("approved-root")]
    [InlineData("default-profile")]
    public void Invalid_or_unsafe_roots_fail_closed(string kind)
    {
        var previous = Environment.GetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, null);
            var root = kind switch
            {
                "outside" => Path.Combine(Path.GetTempPath(), "not-opencode", "smoke-" + Guid.NewGuid().ToString("N")),
                "escape" => Path.Combine(Path.GetTempPath(), "opencode", "..", "escape-" + Guid.NewGuid().ToString("N")),
                "approved-root" => Path.Combine(Path.GetTempPath(), "opencode"),
                "default-profile" => Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LMUPowerPack", "smoke-" + Guid.NewGuid().ToString("N")),
                _ => "relative-smoke-root"
            };
            Assert.False(IsolatedSmokeRuntime.TryCreate(
                [IsolatedSmokeRuntime.ArgumentName, root], out var runtime, out var error));
            Assert.Null(runtime);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            Environment.SetEnvironmentVariable(IsolatedSmokeRuntime.EnvironmentVariableName, previous);
        }
    }

    [Fact]
    public void Smoke_arguments_are_removed_before_photino_receives_them()
    {
        var remaining = IsolatedSmokeRuntime.WithoutSmokeArguments(
            [IsolatedSmokeRuntime.ArgumentName, @"C:\temp\smoke", "--other"]);

        Assert.Equal(["--other"], remaining);
    }

    [Fact]
    public void Missing_argument_value_fails_closed()
    {
        Assert.False(IsolatedSmokeRuntime.TryCreate(
            [IsolatedSmokeRuntime.ArgumentName], out var runtime, out var error));
        Assert.Null(runtime);
        Assert.Contains(IsolatedSmokeRuntime.ArgumentName, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_runtime_comms_and_launch_seam_is_blocked_without_effects()
    {
        var root = NewRoot();
        try
        {
            Assert.True(IsolatedSmokeRuntime.TryCreate(
                [IsolatedSmokeRuntime.ArgumentName, root], out var runtime, out _));
            var bridge = runtime!.CreateBlockingBridge();
            var launcher = runtime.CreateBlockingLauncher();
            var client = runtime.CreateBlockingRestClient();

            var probe = await bridge.ProbeAsync(CancellationToken.None);
            Assert.False(probe.Running);
            Assert.Contains("denies", probe.Detail, StringComparison.OrdinalIgnoreCase);

            var setup = await bridge.SetUpWeekendAsync(Request(), CancellationToken.None);
            Assert.False(setup.Ok);
            Assert.Contains(setup.Steps, step => !step.Ok && step.Detail.Contains("denied", StringComparison.OrdinalIgnoreCase));

            await Assert.ThrowsAsync<LmuAutomationException>(() =>
                bridge.AwaitSessionResultAsync(Expectation(), CancellationToken.None));
            Assert.Null(launcher.ResolveExecutablePath(runtime.Root));
            await Assert.ThrowsAsync<LmuAutomationException>(() =>
                launcher.LaunchAsync(runtime.Root, CancellationToken.None));

            var response = await client.GetAsync("/rest/sessions/GetGameState", CancellationToken.None);
            Assert.Equal(0, response.StatusCode);
            Assert.False(response.Reached);
            Assert.Contains("denies", response.TransportError, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "opencode",
        "isolated-smoke-" + Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static LmuWeekendSetupRequest Request() => new(
        "wec2025", "track", "car", "GT3", ["GT3"], 1, 95,
        [new LmuWeekendSession(SessionKind.Qualifying,
            [new LmuWeatherNode(LmuSkyCover.Clear, 0)],
            new LmuRoadState(LmuTrackRubber.Natural, LmuStandingWater.Dry),
            TimeSpan.FromMinutes(5))],
        1);

    private static LmuSessionExpectation Expectation() => new(
        SessionKind.Qualifying, "track", "car", TimeSpan.FromMinutes(5), DateTime.MinValue);
}
