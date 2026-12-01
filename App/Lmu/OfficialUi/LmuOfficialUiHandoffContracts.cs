using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.NativeContext;

namespace LMUPowerPack.Lmu.OfficialUi;

public sealed record LmuWindowSource(int ProcessId, nint WindowHandle, string ExecutablePath, string WindowTitle);

public enum LmuOfficialUiPage { Unknown, MainMenu, WeekendSettings, SaveList, SavePreview, Loading, SessionMonitor }

public sealed record LmuOfficialWeekendTarget(string Season, string TrackAssetId, string CarAssetId, SessionKind FirstSessionKind);

public sealed record LmuOfficialSaveTarget(string ApiName, string Category, string DisplayName,
    string AbsolutePath, string Sha256, long NativeSessionId, SessionKind Kind,
    string TrackAssetId, string CarAssetId, DateTimeOffset? SavedAtUtc = null);

/// <summary>A process-local preparation token, not proof that a game has loaded or driving has started.</summary>
public sealed record LmuOfficialUiPreparation(Guid Token, LmuOfficialUiPage Page,
    LmuWindowSource Source, DateTimeOffset ObservedAtUtc);

/// <summary>The app activated an official loading-only action. This never authorizes driving input.</summary>
public sealed record LmuOfficialUiLoadReceipt(Guid Token, LmuWindowSource Source,
    DateTime StartedAtUtc, string ActionLabel);

/// <summary>Observed monitor or player driving state, with native identity. No driving action is sent.</summary>
public sealed record LmuOfficialUiMonitorProof(LmuWindowSource Source, string FrameSha256,
    DateTime ObservedAtUtc, LmuNativeLoadWindow LoadWindow, JsonObject NativeSave)
{
    /// <summary>REST-primary proof uses a verified in-game UI-thread receipt, not a screenshot.
    /// Source.WindowHandle is zero for this process-bound path; it is not a captured window.</summary>
    public LmuGameContextReceipt? ContextReceipt { get; init; }
    /// <summary>The player independently clicked Drive before confirmation sampled the monitor.
    /// This is identity/observation recovery, not proof that the monitor was observed or permission to drive.</summary>
    public bool PlayerAlreadyDriving { get; init; }
}

public interface ILmuOfficialUiHandoff
{
    /// <summary>Run native configuration only after reset-prone menu/season navigation and before entering the settings loader.</summary>
    Task<LmuOfficialUiPreparation> PrepareWeekendAsync(LmuOfficialWeekendTarget target,
        Func<CancellationToken, Task> configureBeforeSettings, CancellationToken ct = default);
    Task<LmuOfficialUiPreparation> PrepareSaveAsync(LmuOfficialSaveTarget target, CancellationToken ct = default);
    Task<LmuOfficialUiLoadReceipt> BeginLoadAsync(LmuOfficialUiPreparation preparation, CancellationToken ct = default);
    Task<LmuOfficialUiMonitorProof> WaitForMonitorAsync(LmuOfficialUiLoadReceipt receipt, CancellationToken ct = default);
}

public sealed class LmuOfficialUiException(string message) : Exception(message);
