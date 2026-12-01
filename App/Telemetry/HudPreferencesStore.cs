using System.Text.Json;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Telemetry;

public enum HudAnchor { TopLeft, TopCenter }

public sealed record HudPreferences(int Version = 1, HudAnchor Anchor = HudAnchor.TopLeft,
    int OffsetX = 24, int OffsetY = 24);

/// <summary>HUD-only preferences; never changes LMU settings or career snapshots.</summary>
public sealed class HudPreferencesStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<HudAnchor>(allowIntegerValues: false) }
    };
    private readonly SemaphoreSlim gate = new(1, 1);
    private HudPreferences current = new();
    public HudPreferences Current => Volatile.Read(ref current);
    public string FilePath { get; }
    public string? LoadError { get; }

    public HudPreferencesStore(string? root = null)
    {
        FilePath = Path.Combine(root ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "LMUPowerPack"), "hud-preferences.json");
        try
        {
            if (!File.Exists(FilePath)) return;
            if (new FileInfo(FilePath).Length > 4096) throw new InvalidDataException("HUD preferences file is too large.");
            var saved = JsonSerializer.Deserialize<HudPreferences>(File.ReadAllText(FilePath), Json)
                ?? throw new InvalidDataException("HUD preferences are empty.");
            Validate(saved);
            current = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { LoadError = "HUD uses the default position because preferences could not be read. The original file was preserved. " + ex.Message; }
    }

    public async Task SaveAsync(HudPreferences preferences, CancellationToken ct = default)
    {
        Validate(preferences);
        if (LoadError is not null) throw new InvalidDataException(LoadError);
        await gate.WaitAsync(ct);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // Unique temporary names and atomic replacement keep concurrent app instances from
            // sharing a partial file. Each save replaces the whole HUD-only preference document.
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, preferences, Json, ct);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, FilePath, true);
            Volatile.Write(ref current, preferences);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            finally { gate.Release(); }
        }
    }

    private static void Validate(HudPreferences p)
    {
        if (p.Version != 1 || !Enum.IsDefined(p.Anchor)) throw new InvalidDataException("Unsupported HUD preferences version or anchor.");
        if (p.OffsetX is < -8192 or > 8192 || p.OffsetY is < 0 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(p), "Horizontal offset must be -8192…8192 px; distance from top must be 0…8192 px.");
    }
}
