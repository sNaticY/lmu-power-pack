using LMUPowerPack.Lmu;

namespace LMUPowerPack.App.Ui;

public sealed record LmuConnectionState(bool Connected, bool CatalogReady, bool Refreshing,
    string Message, IReadOnlyList<LmuAsset> Tracks, IReadOnlyList<LmuAsset> Cars)
{
    public static LmuConnectionState Initial => new(false, false, false,
        "LMU connection has not been checked. Start LMU to select a car or start a session.", [], []);
}

/// <summary>
/// Process-local connection evidence, never an entitlement or dispatch authorization.
/// Loads catalogs on the first successful connection of this app instance, then keeps the
/// process-local display cache across reconnects. Session start still checks actual availability.
/// </summary>
public sealed class LmuConnectionGate
{
    internal const string CatalogRefreshedMessage = "LMU connected · availability refreshed. Session start still requires immediate asset checks.";
    private readonly Func<CancellationToken, Task<bool>> _probe;
    private readonly Func<CancellationToken, Task<IReadOnlyList<LmuAsset>>> _tracks;
    private readonly Func<CancellationToken, Task<IReadOnlyList<LmuAsset>>> _cars;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LmuConnectionState _state = LmuConnectionState.Initial;

    public LmuConnectionGate(ILmuBridge bridge, LmuCatalogService catalog)
        : this(async ct => (await bridge.ProbeAsync(ct).ConfigureAwait(false)).Running,
            catalog.GetTracksAsync, catalog.GetVehiclesAsync) { }

    internal LmuConnectionGate(Func<CancellationToken, Task<bool>> probe,
        Func<CancellationToken, Task<IReadOnlyList<LmuAsset>>> tracks,
        Func<CancellationToken, Task<IReadOnlyList<LmuAsset>>> cars)
    { _probe = probe; _tracks = tracks; _cars = cars; }

    public event EventHandler? Changed;
    public LmuConnectionState State => Volatile.Read(ref _state);
    public bool CanUseCatalog => State is { Connected: true, CatalogReady: true, Refreshing: false };

    public async Task CheckAsync(bool refreshCatalog = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var connected = false;
        try
        {
            var running = await _probe(token).ConfigureAwait(false);
            connected = running;
            token.ThrowIfCancellationRequested();
            if (!running)
            {
                Publish(State with { Connected = false, Refreshing = false,
                    Message = "LMU is not connected. Car selection and session actions are disabled. Start LMU; PowerPack will check again." });
                return;
            }
            if (!refreshCatalog && State.CatalogReady)
            {
                if (!State.Connected)
                    Publish(State with { Connected = true, Refreshing = false,
                        Message = "LMU connected · using this app session's cached track and vehicle list. Session start still requires immediate asset checks." });
                return;
            }
            Publish(State with { Connected = true, CatalogReady = false, Refreshing = true,
                Message = "LMU connected. Refreshing track and vehicle availability…" });
            var lists = await Task.WhenAll(_tracks(token), _cars(token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!Valid(lists[0]) || !Valid(lists[1]))
                throw new InvalidOperationException("LMU returned an empty, ambiguous or unreadable asset catalog.");
            Publish(new(true, true, false,
                CatalogRefreshedMessage,
                Array.AsReadOnly(lists[0].ToArray()), Array.AsReadOnly(lists[1].ToArray())));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Publish(State with { Connected = false, CatalogReady = false, Refreshing = false,
                Message = "Connection check canceled. Availability is not verified." });
            throw;
        }
        catch (Exception ex)
        {
            Publish(State with { Connected = connected, CatalogReady = false, Refreshing = false,
                Message = $"LMU availability is not verified. Car selection and session actions are disabled. {ex.Message}" });
        }
        finally { _gate.Release(); }
    }

    private static bool Valid(IReadOnlyList<LmuAsset> assets) => assets.Count > 0
        && assets.All(asset => !string.IsNullOrWhiteSpace(asset.Id))
        && assets.Select(asset => asset.Id).Distinct(StringComparer.Ordinal).Count() == assets.Count;

    private void Publish(LmuConnectionState state)
    {
        Volatile.Write(ref _state, state);
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((EventHandler)handler)(this, EventArgs.Empty); }
            catch (Exception) { /* Detached views cannot fault connection monitoring. */ }
        }
    }
}
