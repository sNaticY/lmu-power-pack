using System.Security.Cryptography;
using System.Text.Json;
using LMUPowerPack.App.Ui.Practice;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;

namespace LMUPowerPack.App.Ui.Career;

/// <summary>Measured anchors with explicitly authorised interpolation. No fabricated measurements.</summary>
public sealed record PlacementBaseline(string Version, string Season, string TrackAssetId,
    string Layout, string CarAssetId, string Conditions, int FixedAi, string ContentVersion,
    IReadOnlyList<PlacementReferenceLap> Laps, string SamplingEvidence);
public sealed record PlacementReferenceLap(int Ai, double Seconds);

public sealed class PlacementSessionService : IDisposable, IAsyncDisposable
{
    public const string Conditions = "qualifying-15m-clear-dry-natural-14:00-solo-wear1-v2";
    private readonly PracticeSessionService _session;
    private readonly OfficialCareerCoordinator _careers;
    private readonly PlacementContent _placement;
    private readonly IDispatchProfileSource _profile;
    private readonly string _baselinePath;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private TaskCompletionSource? _startCompletion;
    private Task? _shutdownTask;
    private CareerId? _career;
    private IReadOnlyList<PlacementBaseline> _frozenBaselines = [];
    private int _starting;
    private bool _disposed;
    private LmuRun? _run;
    public bool IsBusy => Volatile.Read(ref _starting) != 0 || _session.IsBusy;
    public LmuRun? Current => _run;
    public CareerId? CareerId => _career;
    public string Message { get; private set; } = "Monza · 15-minute solo qualifying · 14:00 clear / dry. Shared GT3 baseline · AI 75–100. No safety rating or stars.";
    public double? FastestLapSeconds { get; private set; }
    public bool HasNoValidLap { get; private set; }
    public int NoValidLapNoticeVersion { get; private set; }
    public event EventHandler? Changed;

    public PlacementSessionService(PracticeSessionService session, OfficialCareerCoordinator careers,
        PlacementContent placement, IDispatchProfileSource profile, string baselinePath)
    {
        _session = session; _careers = careers; _placement = placement; _profile = profile;
        _baselinePath = baselinePath;
        _session.Changed += SessionChanged;
    }

    public async Task StartAsync(CareerId id, string car, CancellationToken ct)
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PlacementSessionService));
            if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return;
            completion = _startCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
            var workspace = await _careers.LoadAsync(id, token).ConfigureAwait(false);
            if (workspace.Selected?.Summary.Entry is not { IsRated: false })
                throw new InvalidOperationException("Create a named, pending career before placement. Rated careers are locked.");
            _career = id; FastestLapSeconds = null; _run = null; HasNoValidLap = false;
            // Freeze the baseline version at session start, never derive it from this player's laps.
            var baselinePath = File.Exists(_baselinePath) ? _baselinePath
                : Path.Combine(AppContext.BaseDirectory, "Content", "placement-baselines.json");
            _frozenBaselines = File.Exists(baselinePath)
                ? JsonSerializer.Deserialize<PlacementBaseline[]>(await File.ReadAllTextAsync(baselinePath, token).ConfigureAwait(false),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Placement baseline file is empty.")
                : [];
            if (!_placement.IsReady || _placement.Content is not { } content
                || _placement.TrackInstall is not { } install)
                throw new InvalidOperationException(_placement.Error.Length > 0
                    ? _placement.Error : "Placement content is unavailable.");
            var profile = _profile.Current
                ?? throw new InvalidOperationException(_profile.Reason is { Length: > 0 } reason
                    ? reason : "The reviewed dispatch profile is missing.");
            var dispatch = CareerDispatchBinder.Bind(profile, content.Execution, install)
                ?? throw new InvalidOperationException(
                    "The reviewed dispatch profile has no installed Monza layout; placement cannot load.");
            Message = "Loading Monza placement qualifying. Click Drive yourself in LMU. Return here after exiting the session.";
            Changed?.Invoke(this, EventArgs.Empty);
            var result = await _session.StartAsync(
                new PracticeSessionConfiguration(TimeSpan.FromMinutes(15), car, Solo: true),
                content, dispatch, token).ConfigureAwait(false);
            if (result.Run?.Status == LmuRunStatus.EvidenceCaptured) await ReadResultAsync(token).ConfigureAwait(false);
            else Message = result.Reason.Replace("Practice", "Placement", StringComparison.Ordinal);
        }
        catch (Exception ex) { Message = "Placement remains pending: " + ex.Message; throw; }
        finally
        {
            Interlocked.Exchange(ref _starting, 0);
            lock (_sync) _startCompletion = null;
            completion.TrySetResult();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task CheckResultAsync(CancellationToken ct = default)
    {
        await _session.CheckResultAsync(ct).ConfigureAwait(false);
        if (Current?.Status == LmuRunStatus.EvidenceCaptured) await ReadResultAsync(ct).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReadResultAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        var evidence = Current?.Sessions.SingleOrDefault()?.StandaloneEvidence
            ?? throw new InvalidOperationException("No placement XML has been collected yet. Finish or exit the session in LMU first.");
        var bytes = await File.ReadAllBytesAsync(evidence.Path, token).ConfigureAwait(false);
        if (bytes.LongLength != evidence.Length
            || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(evidence.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Placement XML changed after collection. Retry reading before starting another run.");
        var document = LmuResultParser.Parse(bytes);
        if (document.SessionKind != SessionKind.Qualifying || document.Player is null)
            throw new InvalidDataException("Placement result is not player qualifying.");
        HasNoValidLap = false;
        // LMU removes times from invalid/out laps. Incident-free is not the same as a valid timed lap.
        FastestLapSeconds = document.Player.Laps.Where(l => l.LapTime is { TotalSeconds: > 0 })
            .Select(l => (double?)l.LapTime!.Value.TotalSeconds).Min();
        if (FastestLapSeconds is not { } lap)
        {
            HasNoValidLap = true;
            NoValidLapNoticeVersion++;
            Message = "No valid timed lap. Career remains pending; retry placement or confirm manual AI.";
            return;
        }
        if (_placement.Content is not { } content)
            throw new InvalidOperationException("Placement content is unavailable." );
        var matches = _frozenBaselines.Where(b => b.Season == content.Execution.Season
            && b.TrackAssetId == content.Execution.TrackAssetId && b.Layout == content.Execution.Layout.LayoutKey
            && b.CarAssetId == "*" && b.Conditions == Conditions
            && b.ContentVersion == content.ContentVersion).ToArray();
        if (matches.Length == 0)
        {
            Message = $"Fastest valid lap: {TimeSpan.FromSeconds(lap):m\\:ss\\.fff}. No shared GT3 baseline for these conditions. Confirm manual AI; no rating was invented.";
            return;
        }
        if (matches.Length != 1) throw new InvalidDataException("Ambiguous placement baseline versions.");
        var baseline = matches[0];
        var ai = Match(baseline, lap);
        await _careers.ConfirmPlacementAsync(_career!.Value, ai, baseline.Version, lap, token).ConfigureAwait(false);
        Message = $"Placement complete · fastest {TimeSpan.FromSeconds(lap):m\\:ss\\.fff} · initial AI {ai} · {baseline.Version}. Adjust difficulty by up to ±5 in Settings, within 75–100.";
    }

    public static int Match(PlacementBaseline baseline, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || string.IsNullOrWhiteSpace(baseline.Version)
            || string.IsNullOrWhiteSpace(baseline.SamplingEvidence) || baseline.Laps is null
            || baseline.Laps.Count < 2 || baseline.Laps.Any(l => l.Ai is < 75 or > 100)
            || baseline.Laps.Select(l => l.Ai).Distinct().Count() != baseline.Laps.Count
            || baseline.Laps.Any(l => !double.IsFinite(l.Seconds) || l.Seconds <= 0))
            throw new InvalidDataException("Baseline requires unique measured AI anchors from 75 to 100 and sampling evidence.");
        var ordered = baseline.Laps.OrderBy(l => l.Ai).ToArray();
        if (ordered[0].Ai != 75 || ordered[^1].Ai != 100
            || ordered.Zip(ordered.Skip(1)).Any(pair => pair.First.Seconds <= pair.Second.Seconds))
            throw new InvalidDataException("Baseline must span AI 75–100 with strictly decreasing reference times.");
        if (seconds >= ordered[0].Seconds) return 75;
        if (seconds <= ordered[^1].Seconds) return 100;
        var nearest = 75;
        var distance = double.PositiveInfinity;
        for (var i = 0; i < ordered.Length - 1; i++)
        {
            var lower = ordered[i];
            var upper = ordered[i + 1];
            for (var ai = lower.Ai; ai <= upper.Ai; ai++)
            {
                var reference = lower.Seconds + (upper.Seconds - lower.Seconds) * (ai - lower.Ai) / (upper.Ai - lower.Ai);
                var delta = Math.Abs(reference - seconds);
                // Ascending AI and tolerance keep exact midpoint ties at the lower level.
                if (delta < distance - 1e-9) { nearest = ai; distance = delta; }
            }
        }
        return nearest;
    }

    public Task CancelAsync() => _session.CancelAsync();
    private void SessionChanged(object? sender, LmuRun run) { _run = run; Changed?.Invoke(this, EventArgs.Empty); }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            return new ValueTask(_shutdownTask ??= Task.Run(ShutdownCoreAsync));
        }
    }

    private async Task ShutdownCoreAsync()
    {
        Task? completion;
        lock (_sync) completion = _startCompletion?.Task;
        _lifetime.Cancel();
        _session.Changed -= SessionChanged;
        try
        {
            if (completion is not null) await completion.ConfigureAwait(false);
        }
        finally
        {
            // This session instance is created only for Placement; it is not the shared Practice
            // service. Releasing it here cannot dispose another entry's coordinator.
            try { await _session.DisposeAsync().ConfigureAwait(false); }
            finally { _lifetime.Dispose(); }
        }
    }

    // Synchronous fallback for DI/legacy callers; the placement operation never needs the UI context.
    public void Dispose() => DisposeAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
}
