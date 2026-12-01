using System.Text.Json;

namespace LMUPowerPack.Telemetry;

/// <summary>Append-only evidence, separate from career and XML settlement. Each segment is new;
/// neither a crash nor reconnect overwrites a previous segment. No automatic deletion.</summary>
public sealed class TelemetryRecordingStore(string? root = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string DirectoryPath { get; } = Path.Combine(root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LMUPowerPack"), "telemetry");

    public TelemetryRecording Begin(TelemetryBinding binding, TelemetryFrame first)
    {
        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(DirectoryPath, id);
        Directory.CreateDirectory(directory);
        return new(directory, new(1, id, binding, first.CapturedAtUtc, null, first.Track, first.NativeSession,
            0, 0, first.SessionSeconds, first.SessionSeconds, first.SessionStarted || first.Phase is <= 4,
            false, false, "Recording", null));
    }

    public async Task<IReadOnlyList<TelemetrySummary>> ReadAsync(string attemptId, string sessionKind, CancellationToken ct = default)
    {
        var result = new List<TelemetrySummary>();
        if (!Directory.Exists(DirectoryPath)) return result;
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "summary.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > 32768) continue;
                var summary = JsonSerializer.Deserialize<TelemetrySummary>(await File.ReadAllTextAsync(path, ct), Json);
                if (summary is { Version: 1 } && summary.Binding.AttemptId == attemptId && summary.Binding.Kind.ToString() == sessionKind)
                    result.Add(summary);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return result.OrderByDescending(s => s.StartedAtUtc).ToArray();
    }
}

public sealed class TelemetryRecording : IDisposable
{
    private readonly string directory;
    private readonly FileStream stream;
    private readonly StreamWriter writer;
    private DateTime lastFlush;
    private bool closed;
    public TelemetrySummary Summary { get; private set; }

    internal TelemetryRecording(string directory, TelemetrySummary summary)
    {
        this.directory = directory;
        Summary = summary;
        stream = new FileStream(Path.Combine(directory, "frames.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true);
        try { SaveSummary(); }
        catch { writer.Dispose(); stream.Dispose(); throw; }
    }

    public void Append(TelemetryFrame frame)
    {
        if (closed) throw new InvalidOperationException("Recording is closed.");
        writer.WriteLine(JsonSerializer.Serialize(frame, TelemetryRecordingStore.Json));
        Summary = Summary with { Samples = Summary.Samples + 1,
            DrivingSamples = Summary.DrivingSamples + (frame.InRealtime && frame.Player is not null ? 1 : 0),
            LastSessionSeconds = frame.SessionSeconds, SawEnd = Summary.SawEnd || frame.SessionEnded || frame.Phase == 8 };
        if (frame.CapturedAtUtc - lastFlush >= TimeSpan.FromSeconds(1))
        {
            writer.Flush(); stream.Flush(true); SaveSummary(); lastFlush = frame.CapturedAtUtc;
        }
    }

    public void MarkGap(string reason)
    {
        if (Summary.HasGaps && Summary.Reason == reason) return;
        Summary = Summary with { HasGaps = true, Reason = reason }; SaveSummary();
    }

    public void Close(bool observedEnd, string reason)
    {
        if (closed) return;
        Summary = Summary with { EndedAtUtc = DateTime.UtcNow, SawEnd = Summary.SawEnd || observedEnd,
            State = "Closed", Reason = reason };
        try { writer.Flush(); stream.Flush(true); SaveSummary(); }
        finally { closed = true; writer.Dispose(); stream.Dispose(); }
    }

    private void SaveSummary()
    {
        var temp = Path.Combine(directory, "summary.tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(Summary, TelemetryRecordingStore.Json));
        File.Move(temp, Path.Combine(directory, "summary.json"), true);
    }

    public void Dispose() => Close(false, "Recorder stopped before a confirmed session end.");
}
