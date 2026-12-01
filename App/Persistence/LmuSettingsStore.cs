#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Public view of the persisted LMU automation settings. Carries only preferences; ownership is
/// never persisted, and no value here causes a launch or a write on its own (see
/// <see cref="LmuSettingsStore"/>).
/// </summary>
public sealed record LmuSettings
{
    public int SchemaVersion { get; init; }

    /// <summary>Resolved LMU install directory, or null when not yet configured.</summary>
    public string? InstallDirectory { get; init; }

    /// <summary>Content season id (e.g. "wec2025"), or null when unset.</summary>
    public string? Season { get; init; }

    /// <summary>Player's own car class (e.g. "LMGT3"), or null when unset.</summary>
    public string? CarClass { get; init; }

    /// <summary>Simulator-native IDs selected from an explicit live catalog refresh.</summary>
    public string? TrackAssetId { get; init; }
    public string? CarAssetId { get; init; }

    /// <summary>Grid-filter class names for getGrid (e.g. ["GT3"]).</summary>
    public IReadOnlyList<string> GridFilterNames { get; init; } = [];

    /// <summary>Expected field size; an expectation, not an instruction (0 = unset).</summary>
    public int ParticipantCount { get; init; }

    /// <summary>AI strength in the product range 75..100.</summary>
    public double AiDifficulty { get; init; }

    public TimeSpan PracticeLength { get; init; }
    public TimeSpan QualifyingLength { get; init; }
    public TimeSpan RaceLength { get; init; }

    /// <summary>Whether StartAsync may launch the game when it is not already running.</summary>
    public bool AutoLaunch { get; init; }

    /// <summary>
    /// Safe defaults: no install dir, no season, no grid filter, AI 95 (in-range), 30/15/30-minute
    /// sessions, and — critically — AutoLaunch false so the app never launches or writes the game
    /// on startup. All automation is user-explicit.
    /// </summary>
    public static LmuSettings Default(int schemaVersion) => new()
    {
        SchemaVersion = schemaVersion,
        AiDifficulty = 95,
        PracticeLength = TimeSpan.FromMinutes(30),
        QualifyingLength = TimeSpan.FromMinutes(15),
        RaceLength = TimeSpan.FromMinutes(30),
        AutoLaunch = false,
    };
}

/// <summary>On-disk shape; strings/doubles only so the JSON is independent of domain types.</summary>
internal sealed record LmuSettingsFile
{
    public int SchemaVersion { get; init; }
    public string? InstallDirectory { get; init; }
    public string? Season { get; init; }
    public string? CarClass { get; init; }
    public string? TrackAssetId { get; init; }
    public string? CarAssetId { get; init; }
    public List<string>? GridFilterNames { get; init; }
    public int ParticipantCount { get; init; }
    public double AiDifficulty { get; init; }
    public double PracticeLengthMinutes { get; init; }
    public double QualifyingLengthMinutes { get; init; }
    public double RaceLengthMinutes { get; init; }
    public bool AutoLaunch { get; init; }
}

/// <summary>
/// Durable store for LMU automation settings, kept in its own versioned file
/// (<c>lmu-settings.json</c>) separate from the draft career snapshot. Mirrors the
/// <see cref="Gt3SelectionStore"/> durability contract: temp file + flush + atomic promote with a
/// <c>.bak</c>, an exclusive <c>.lock</c> plus in-process <see cref="SemaphoreSlim"/>, and
/// fail-closed on corrupt/unknown-schema files (never silently reset or overwrite).
/// <para>
/// The default directory is <c>%LocalAppData%\LMUPowerPack</c>; inject a directory (tests use an
/// approved local temp dir) to relocate. No operation here launches or writes the game.
/// </para>
/// </summary>
public class LmuSettingsStore
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultFileName = "lmu-settings.json";

    public const int AiMin = 75;
    public const int AiMax = 100;

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    private readonly string _directory;
    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly string _backupPath;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json;
    private string _currentInstallDirectory = string.Empty;

    public string DirectoryPath => _directory;
    public string FilePath => _filePath;
    /// <summary>Non-blocking, safe install snapshot for the result watcher. Never used to start a run.</summary>
    public string CurrentInstallDirectory => _currentInstallDirectory;

    public LmuSettingsStore(string? directory = null, string? fileName = null, TimeSpan? lockTimeout = null)
    {
        _directory = directory ?? DefaultDirectory();
        var name = string.IsNullOrWhiteSpace(fileName) ? DefaultFileName : fileName;
        _filePath = Path.Combine(_directory, name);
        _lockFilePath = _filePath + ".lock";
        _backupPath = _filePath + ".bak";
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
        _json = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
    }

    /// <summary>Loads the current settings; safe defaults when no file exists; fail-closed on corrupt.</summary>
    public async Task<LmuSettings> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var file = await ReadFileAsync(ct).ConfigureAwait(false);
        var settings = Map(file);
        _currentInstallDirectory = settings.InstallDirectory ?? string.Empty;
        return settings;
    }

    /// <summary>Validates and durably persists the given settings.</summary>
    public async Task<LmuSettings> SaveAsync(LmuSettings settings, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (settings is null)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "settings is required.");

        var file = Map(settings);
        Validate(file);
        file = file with { SchemaVersion = CurrentSchemaVersion };

        await MutateAsync(ct, _ => (file, file)).ConfigureAwait(false);
        _currentInstallDirectory = settings.InstallDirectory ?? string.Empty;
        return Map(file);
    }

    private static string DefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }

    private static LmuSettingsFile Map(LmuSettings s) => new()
    {
        SchemaVersion = s.SchemaVersion,
        InstallDirectory = s.InstallDirectory,
        Season = s.Season,
        CarClass = s.CarClass,
        TrackAssetId = s.TrackAssetId,
        CarAssetId = s.CarAssetId,
        GridFilterNames = s.GridFilterNames.ToList(),
        ParticipantCount = s.ParticipantCount,
        AiDifficulty = s.AiDifficulty,
        PracticeLengthMinutes = s.PracticeLength.TotalMinutes,
        QualifyingLengthMinutes = s.QualifyingLength.TotalMinutes,
        RaceLengthMinutes = s.RaceLength.TotalMinutes,
        AutoLaunch = s.AutoLaunch,
    };

    private static LmuSettings Map(LmuSettingsFile f) => new()
    {
        SchemaVersion = f.SchemaVersion,
        InstallDirectory = f.InstallDirectory,
        Season = f.Season,
        CarClass = f.CarClass,
        TrackAssetId = f.TrackAssetId,
        CarAssetId = f.CarAssetId,
        GridFilterNames = f.GridFilterNames ?? [],
        ParticipantCount = f.ParticipantCount,
        AiDifficulty = f.AiDifficulty,
        PracticeLength = TimeSpan.FromMinutes(f.PracticeLengthMinutes),
        QualifyingLength = TimeSpan.FromMinutes(f.QualifyingLengthMinutes),
        RaceLength = TimeSpan.FromMinutes(f.RaceLengthMinutes),
        AutoLaunch = f.AutoLaunch,
    };

    private async Task<LmuSettingsFile> ReadFileAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return Map(LmuSettings.Default(CurrentSchemaVersion));

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_filePath, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return Map(LmuSettings.Default(CurrentSchemaVersion));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                $"Settings file '{_filePath}' could not be read.", ex);
        }

        return ParseAndValidate(bytes);
    }

    private LmuSettingsFile ParseAndValidate(byte[] bytes)
    {
        LmuSettingsFile? file;
        try
        {
            file = JsonSerializer.Deserialize<LmuSettingsFile>(bytes, _json);
        }
        catch (JsonException ex)
        {
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                $"Settings file '{_filePath}' is malformed or contains unsupported fields.", ex);
        }

        if (file is null)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, $"Settings file '{_filePath}' is empty.");

        if (file.SchemaVersion != CurrentSchemaVersion)
            throw new LmuPersistenceException(LmuPersistenceError.UnknownSchemaVersion,
                $"Settings file '{_filePath}' has schema version {file.SchemaVersion}; this app supports {CurrentSchemaVersion}.");

        Validate(file);
        return file;
    }

    private static void Validate(LmuSettingsFile file)
    {
        if (double.IsNaN(file.AiDifficulty) || double.IsInfinity(file.AiDifficulty))
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                $"AI difficulty '{file.AiDifficulty}' is not a finite number.");
        if (file.AiDifficulty < AiMin || file.AiDifficulty > AiMax)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                $"AI difficulty {file.AiDifficulty:0.##} is outside {AiMin}..{AiMax}.");

        if (file.Season is not null && !LmuSeasonContent.IsKnownSeason(file.Season))
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                $"Unknown LMU season '{file.Season}'.");
        if (file.CarClass is not null && LmuSeasonContent.GridFilterName(file.CarClass) is null)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                $"Unknown LMU car class '{file.CarClass}'.");

        if (file.GridFilterNames is not null && file.GridFilterNames.Any(name => string.IsNullOrWhiteSpace(name)))
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                "Grid filter names must not contain null or blank entries.");

        foreach (var (name, minutes) in new[]
        {
            ("Practice length", file.PracticeLengthMinutes),
            ("Qualifying length", file.QualifyingLengthMinutes),
            ("Race length", file.RaceLengthMinutes),
        })
        {
            if (double.IsNaN(minutes) || double.IsInfinity(minutes) || minutes <= 0)
                throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                    $"{name} must be a positive duration.");
        }
    }

    private async Task<T> MutateAsync<T>(CancellationToken ct, Func<LmuSettingsFile, (LmuSettingsFile Next, T Result)> mutate)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (await AcquireProcessLockAsync(ct).ConfigureAwait(false))
            {
                var file = await ReadFileAsync(ct).ConfigureAwait(false);
                var (next, result) = mutate(file);
                Validate(next);
                await WriteFileAsync(next, ct).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteFileAsync(LmuSettingsFile file, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, _json);
        Directory.CreateDirectory(_directory);
        var tempPath = _filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            var targetExists = File.Exists(_filePath);
            CommitSnapshot(tempPath, targetExists);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LmuPersistenceException(LmuPersistenceError.WriteFailed,
                "Settings commit failed; the previous settings remain intact.", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>Virtual seam so tests can inject a deterministic commit failure.</summary>
    protected virtual void CommitSnapshot(string tempPath, bool targetExists)
    {
        if (!targetExists)
        {
            File.Move(tempPath, _filePath);
        }
        else
        {
            File.Replace(tempPath, _filePath, _backupPath);
        }
    }

    private async Task<IDisposable> AcquireProcessLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fs = new FileStream(_lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return new LockLease(fs);
            }
            catch (IOException)
            {
                if (sw.Elapsed >= _lockTimeout)
                    throw new LmuPersistenceException(LmuPersistenceError.LockTimeout,
                        $"Could not acquire the writer lock '{_lockFilePath}' within {_lockTimeout}.");
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort: a stale temp file is harmless and never read.
        }
    }

    private sealed class LockLease : IDisposable
    {
        private readonly FileStream _stream;
        public LockLease(FileStream stream) => _stream = stream;
        public void Dispose() => _stream.Dispose();
    }
}
