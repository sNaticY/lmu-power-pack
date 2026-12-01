using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Launches Le Mans Ultimate. Explicit user start only — nothing here launches on app startup, and
/// the launch panel or coordinator calls it only after the user explicitly starts the game or a run.
/// </summary>
public interface ILmuGameLauncher
{
    bool IsRunning => false;
    string? AutomationBlockReason => null;
    /// <summary>Steam app launch URI (informational; <see cref="LaunchAsync"/> does not fall back to it).</summary>
    string SteamLaunchUri { get; }

    /// <summary>Resolves the game executable path from an install directory, or null.</summary>
    string? ResolveExecutablePath(string installDirectory);

    /// <summary>Launches the game (fire-and-forget). Rejects an install dir without a recognized
    /// executable; readiness is awaited separately.</summary>
    Task LaunchAsync(string installDirectory, CancellationToken ct);

    Task LaunchAsync(string installDirectory, bool vr, CancellationToken ct) => vr
        ? throw new NotSupportedException("This launcher does not support VR.")
        : LaunchAsync(installDirectory, ct);
}

/// <summary>
/// Production launcher. The <c>steam://rungameid/2399420</c> URI is informational only; launching
/// requires a recognized executable in the install directory — a bare folder must not silently
/// fall back to a Steam launch. <see cref="LaunchAsync"/> requires an explicit user action.
/// </summary>
public sealed class LmuGameLauncher : ILmuGameLauncher, IDisposable
{
    public const string SteamAppLaunchUri = "steam://rungameid/2399420";

    private static readonly string[] ExecutableCandidates =
    [
        "Le Mans Ultimate.exe",
        "LeMansUltimate.exe",
        Path.Combine("Bin64", "LeMansUltimate.exe"),
    ];
    private readonly object gate = new();
    private Process? launchedProcess;

    public string? AutomationBlockReason
    {
        get
        {
            var processes = Process.GetProcessesByName("Le Mans Ultimate");
            try { return processes.Select(LmuProcessProtection.BlockReason).FirstOrDefault(reason => reason is not null); }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (gate)
            {
                if (launchedProcess is { HasExited: false }) return true;
                return new[] { "Le Mans Ultimate", "LeMansUltimate" }.Any(name =>
                {
                    var processes = Process.GetProcessesByName(name);
                    try { return processes.Length > 0; }
                    finally { foreach (var process in processes) process.Dispose(); }
                });
            }
        }
    }

    public string SteamLaunchUri => SteamAppLaunchUri;

    public string? ResolveExecutablePath(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
            return null;

        return ExecutableCandidates
            .Select(name => Path.Combine(installDirectory, name))
            .FirstOrDefault(File.Exists);
    }

    internal ProcessStartInfo CreateStartInfo(string installDirectory, bool vr)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
            throw new InvalidOperationException("LMU install directory is not configured.");
        if (!Directory.Exists(installDirectory))
            throw new InvalidOperationException($"LMU install directory '{installDirectory}' does not exist.");

        var exe = ResolveExecutablePath(installDirectory)
            ?? throw new InvalidOperationException(
                $"No recognized LMU executable in '{installDirectory}'; refusing to launch.");

        var start = new ProcessStartInfo(Path.GetFullPath(exe))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetFullPath(installDirectory),
        };
        if (vr) start.ArgumentList.Add("+VR");
        return start;
    }

    public Task LaunchAsync(string installDirectory, CancellationToken ct) => LaunchAsync(installDirectory, false, ct);

    public Task LaunchAsync(string installDirectory, bool vr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = CreateStartInfo(installDirectory, vr);
        lock (gate)
        {
            if (IsRunning)
                throw new InvalidOperationException("LMU is already running. Wait for its main menu; PowerPack will connect automatically.");
            ct.ThrowIfCancellationRequested();
            launchedProcess?.Dispose();
            launchedProcess = Process.Start(start)
                ?? throw new InvalidOperationException("LMU did not create a process.");
        }
        return Task.CompletedTask;
    }

    public void Dispose() { lock (gate) { launchedProcess?.Dispose(); launchedProcess = null; } }
}
