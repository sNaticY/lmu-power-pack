#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Ui.Official;

/// <summary>
/// Development/integration fixture actions. Production registers the unavailable variant; the UI
/// must not render these controls unless <see cref="IsAvailable"/> is true.
/// </summary>
public interface IOfficialFixtureActions
{
    bool IsAvailable { get; }
    OfficialExecutionControl CreateControl(OfficialAttemptBinding binding);
    LmuWeekendSetupRequest CreateRequest(OfficialAttemptBinding binding);
    Task WriteMidSessionSaveAsync(CancellationToken ct = default);
    Task WriteResumedResultAsync(CancellationToken ct = default);
}

/// <summary>Production stub: every fixture action refuses and never writes a file.</summary>
public sealed class UnavailableOfficialFixtureActions : IOfficialFixtureActions
{
    public bool IsAvailable => false;

    public OfficialExecutionControl CreateControl(OfficialAttemptBinding binding) =>
        throw new InvalidOperationException("The integration fixture is not enabled.");

    public LmuWeekendSetupRequest CreateRequest(OfficialAttemptBinding binding) =>
        throw new InvalidOperationException("The integration fixture is not enabled.");

    public Task WriteMidSessionSaveAsync(CancellationToken ct = default) =>
        throw new InvalidOperationException("The integration fixture is not enabled.");

    public Task WriteResumedResultAsync(CancellationToken ct = default) =>
        throw new InvalidOperationException("The integration fixture is not enabled.");
}
