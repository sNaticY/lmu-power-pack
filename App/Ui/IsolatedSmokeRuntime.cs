using System.Net.Http;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Ui;

/// <summary>
/// Explicit, opt-in real-window smoke runtime. It routes every application persistence object to
/// one validated directory under the approved temp/opencode root, points WebView2 at its own
/// profile folder, and replaces every LMU/Steam/probe/catalog HTTP/launch seam with a blocking
/// implementation. It performs no LMU work and never deletes directories. Network is blocked;
/// Program's explicit --error-reporting-test opt-in permits Sentry error reports (consent-gated)
/// and manually submitted feedback, retaining these blocking LMU implementations and isolated settings.
/// </summary>
internal sealed class IsolatedSmokeRuntime
{
    internal const string ArgumentName = "--offline-smoke-root";
    internal const string EnvironmentVariableName = "LMUPOWERPACK_OFFLINE_SMOKE_ROOT";
    internal const string WebView2UserDataVariable = "WEBVIEW2_USER_DATA_FOLDER";
    internal const string RootMarker = "offline-smoke";

    private IsolatedSmokeRuntime(string root)
    {
        Root = root;
        DraftDirectory = Path.Combine(root, "draft");
        Gt3SelectionDirectory = Path.Combine(root, "gt3");
        SettingsDirectory = Path.Combine(root, "settings");
        RunDirectory = Path.Combine(root, "run");
        EvidenceDirectory = Path.Combine(root, "evidence");
        OfficialDirectory = Path.Combine(root, "official");
        FixtureDirectory = Path.Combine(root, "official-dev");
        WebView2UserDataFolder = Path.Combine(root, "webview2");
    }

    internal string Root { get; }
    internal string DraftDirectory { get; }
    internal string Gt3SelectionDirectory { get; }
    internal string SettingsDirectory { get; }
    internal string RunDirectory { get; }
    internal string EvidenceDirectory { get; }
    internal string OfficialDirectory { get; }
    internal string FixtureDirectory { get; }
    internal string WebView2UserDataFolder { get; }

    internal IReadOnlyDictionary<string, string> EnvironmentVariables =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WebView2UserDataVariable] = WebView2UserDataFolder
        };

    /// <summary>
    /// Parses only an explicit command-line root or explicit environment root. No flag/environment
    /// means normal production behavior is unchanged. Invalid explicit input fails closed.
    /// </summary>
    internal static bool TryCreate(
        string[] args, out IsolatedSmokeRuntime? runtime, out string? error)
    {
        runtime = null;
        error = null;
        var hasArgument = TryReadArgument(args, out var argumentRoot);
        var environmentRoot = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        var rawRoot = hasArgument ? argumentRoot : environmentRoot;
        if (!hasArgument && environmentRoot is null) return true;
        if (string.IsNullOrWhiteSpace(rawRoot))
        {
            error = hasArgument
                ? $"{ArgumentName} requires a non-blank absolute path."
                : $"{EnvironmentVariableName} must be a non-blank absolute path.";
            return false;
        }
        if (!TryValidateRoot(rawRoot, out var normalized, out error)) return false;
        runtime = new IsolatedSmokeRuntime(normalized);
        return true;
    }

    /// <summary>Removes only the smoke-root flag/value before forwarding args to Photino.</summary>
    internal static string[] WithoutSmokeArguments(string[] args)
    {
        var remaining = new List<string>(args.Length);
        for (var index = 0; index < args.Length; index++)
        {
            if (string.Equals(args[index], ArgumentName, StringComparison.Ordinal))
            {
                index++;
                continue;
            }
            remaining.Add(args[index]);
        }
        return remaining.ToArray();
    }

    /// <summary>Creates the isolated directories and points WebView2's supported env at them.</summary>
    internal void Prepare()
    {
        foreach (var directory in new[]
                 {
                     Root, DraftDirectory, Gt3SelectionDirectory, SettingsDirectory, RunDirectory,
                     EvidenceDirectory, OfficialDirectory, FixtureDirectory, WebView2UserDataFolder
                 })
            Directory.CreateDirectory(directory);
        foreach (var pair in EnvironmentVariables)
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
    }

    /// <summary>Blocking LMU bridge: every operation fails closed and never touches the game.</summary>
    internal ILmuBridge CreateBlockingBridge() => new BlockingBridge();

    /// <summary>Blocking launcher: no executable is resolved and launch always fails closed.</summary>
    internal ILmuGameLauncher CreateBlockingLauncher() => new BlockingLauncher();

    /// <summary>
    /// LMU REST client whose handler throws before any socket is opened. The existing LmuRestClient
    /// maps that to a zero-status transport failure, which availability/catalog/probe code treats as
    /// unreachable rather than as ownership or game state.
    /// </summary>
    internal LmuRestClient CreateBlockingRestClient() => new(
        new HttpClient(new BlockingHttpHandler())
        {
            BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress),
            Timeout = TimeSpan.FromSeconds(5)
        });

    private static bool TryReadArgument(string[] args, out string? root)
    {
        root = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (!string.Equals(args[index], ArgumentName, StringComparison.Ordinal)) continue;
            root = index + 1 < args.Length ? args[index + 1] : null;
            return true;
        }
        return false;
    }

    private static bool TryValidateRoot(string raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (!Path.IsPathFullyQualified(raw))
        {
            error = $"The isolated smoke root must be an absolute path: '{raw}'.";
            return false;
        }
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"The isolated smoke root is invalid: {exception.Message}";
            return false;
        }

        var approvedRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), "opencode")));
        if (!IsUnder(normalized, approvedRoot))
        {
            error = $"The isolated smoke root must be a child of '{approvedRoot}'.";
            return false;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var defaultProfile = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(localAppData, "LMUPowerPack")));
            if (IsUnderOrEqual(normalized, defaultProfile))
            {
                error = "The isolated smoke root must not be the default LMUPowerPack profile or a child of it.";
                return false;
            }
        }

        if (string.Equals(normalized, approvedRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = "The isolated smoke root must be a child of the approved opencode root, not the shared root itself.";
            return false;
        }
        if (File.Exists(normalized))
        {
            error = "The isolated smoke root must be a directory path, not an existing file.";
            return false;
        }
        return true;
    }

    private static bool IsUnder(string path, string parent) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderOrEqual(string path, string parent) =>
        string.Equals(path, Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase)
        || IsUnder(path, parent);

    private sealed class BlockingBridge : ILmuBridge
    {
        public string SimulatorId => "LMU";

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LmuSimulatorStatus(false,
                "Offline smoke mode denies every LMU probe."));

        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(
            LmuWeekendSetupRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new LmuWeekendSetupReport(false,
                [new LmuSetupStep("Offline smoke", false, "LMU automation is denied.")], [], []));

        public Task<LmuCollectedSession> AwaitSessionResultAsync(
            LmuSessionExpectation expectation, CancellationToken cancellationToken) =>
            Task.FromException<LmuCollectedSession>(
                new LmuAutomationException("Offline smoke mode denies LMU result collection."));
    }

    private sealed class BlockingLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "offline-smoke:denied";

        public string? ResolveExecutablePath(string installDirectory) => null;

        public Task LaunchAsync(string installDirectory, CancellationToken ct) =>
            Task.FromException(new LmuAutomationException("Offline smoke mode denies LMU/Steam launch."));
    }

    private sealed class BlockingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException($"Offline smoke mode denies HTTP '{request.RequestUri}'."));
    }
}
