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
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Durable store for the offline career draft snapshot.
///
/// Contract for the UI / composition root:
/// - Register a single instance (e.g. <c>services.AddSingleton(new DraftCareerStore())</c>), then
///   call <see cref="LoadAsync"/> on startup, <see cref="CreateAsync"/> when creating a career,
///   <see cref="SelectAsync"/> when switching slots, and <see cref="RenameAsync"/> when renaming.
/// - The default directory is <c>%LocalAppData%\LMUPowerPack</c>; the repository is never written
///   to by default. Inject a directory (tests use an approved local temp dir) to relocate.
///
/// Durability / evidence-before-commit:
/// - One versioned JSON file holds every slot and the selection; slots/selection are never split
///   across files.
/// - A mutation serializes, writes a temp file in the same directory, flushes to disk
///   (<c>Flush(true)</c>), then atomically promotes it: rename on the first write, and
///   <c>File.Replace</c> with a <c>.bak</c> of the previous snapshot afterwards. The in-memory
///   result is returned only after the file is durably committed; a failed commit leaves the
///   previous snapshot intact and readable and surfaces <see cref="DraftPersistenceError.WriteFailed"/>.
/// - A single writer is enforced across processes with an exclusive <c>.lock</c> file opened with
///   <see cref="FileShare.None"/>, plus a local <see cref="SemaphoreSlim"/> for same-process
///   serialization.
/// - Corrupt or unknown-schema files fail safely: <see cref="LoadAsync"/> throws
///   <see cref="DraftPersistenceException"/> and never silently resets or overwrites the file.
///
/// v1 is OFFLINE-DRAFT only: no official claims, results, sessions, or ownership are persisted.
/// This store intentionally rejects any snapshot carrying such fields. Future formal settlement
/// must follow evidence-before-commit — persist and verify the result evidence first, then commit
/// the settled facts in one atomic replace. Until that flow exists, a draft must not accept
/// official claims/results, which is enforced via <see cref="JsonUnmappedMemberHandling.Disallow"/>,
/// a manual-only <see cref="AiStrengthSource"/>, and validation that every slot is R / 2.5 / Manual.
/// </summary>
public class DraftCareerStore
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultFileName = "careers.draft.json";
    public const int AiStrengthMin = 75;
    public const int AiStrengthMax = 100;
    public const int NameMaxLength = 64;
    public const decimal InitialLicenseScore = 2.5m;

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    private readonly string _directory;
    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly string _backupPath;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json;

    public string DirectoryPath => _directory;

    /// <summary>Resolved path of the single snapshot file this store reads and writes.</summary>
    public string FilePath => _filePath;

    public DraftCareerStore(string? directory = null, string? fileName = null, TimeSpan? lockTimeout = null)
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
        _json.Converters.Add(new JsonStringEnumConverter());
        _json.Converters.Add(new CareerIdJsonConverter());
    }

    /// <summary>
    /// Loads the current snapshot. Returns an empty workspace when no snapshot exists yet, and
    /// throws <see cref="DraftPersistenceException"/> for corrupt or unknown-schema files (without
    /// modifying them).
    /// </summary>
    public Task<DraftWorkspace> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ReadSnapshotAsync(ct);
    }

    /// <summary>
    /// Creates a new career slot from the given name and initial AI strength, selects it, and
    /// durably commits it. The new career is always R / 2.5 / Manual (draft-only).
    /// </summary>
    public async Task<DraftCareer> CreateAsync(string? name, int initialAiStrength, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = NormalizeName(name, DraftPersistenceError.InvalidInput);
        ValidateAiRange(initialAiStrength, DraftPersistenceError.InvalidInput);

        return await MutateAsync(ct, ws =>
        {
            var id = NewCareerId(ws);
            var career = new DraftCareer
            {
                CareerId = id,
                Name = normalized,
                InitialAiStrength = initialAiStrength,
                LicenseGrade = LicenseGrade.R,
                LicenseScore = InitialLicenseScore,
                Source = AiStrengthSource.Manual,
            };
            var slots = new List<DraftCareer>(ws.Slots!) { career };
            var next = ws with { SchemaVersion = CurrentSchemaVersion, Slots = slots, SelectedId = id.Value };
            return (next, career);
        }).ConfigureAwait(false);
    }

    /// <summary>Selects an existing career slot and durably commits the selection.</summary>
    public async Task<DraftCareer> SelectAsync(CareerId careerId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return await MutateAsync(ct, ws =>
        {
            var slot = FindSlot(ws, careerId)
                ?? throw new DraftPersistenceException(DraftPersistenceError.InvalidInput, $"Unknown career id '{careerId.Value}'.");
            return (ws with { SelectedId = careerId.Value }, slot);
        }).ConfigureAwait(false);
    }

    /// <summary>Renames an existing career slot (trims/length-validates) and durably commits it.</summary>
    public async Task<DraftCareer> RenameAsync(CareerId careerId, string? newName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = NormalizeName(newName, DraftPersistenceError.InvalidInput);

        return await MutateAsync(ct, ws =>
        {
            var slots = new List<DraftCareer>(ws.Slots!);
            for (var i = 0; i < slots.Count; i++)
            {
                if (slots[i].CareerId == careerId)
                {
                    var updated = slots[i] with { Name = normalized };
                    slots[i] = updated;
                    return (ws with { Slots = slots }, updated);
                }
            }
            throw new DraftPersistenceException(DraftPersistenceError.InvalidInput, $"Unknown career id '{careerId.Value}'.");
        }).ConfigureAwait(false);
    }

    private static string DefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }

    private async Task<DraftWorkspace> ReadSnapshotAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return DraftWorkspace.Empty(CurrentSchemaVersion);

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_filePath, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return DraftWorkspace.Empty(CurrentSchemaVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Snapshot '{_filePath}' could not be read.", ex);
        }

        return ParseAndValidate(bytes);
    }

    private DraftWorkspace ParseAndValidate(byte[] bytes)
    {
        DraftWorkspace? ws;
        try
        {
            ws = JsonSerializer.Deserialize<DraftWorkspace>(bytes, _json);
        }
        catch (JsonException ex)
        {
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Snapshot '{_filePath}' is malformed or contains unsupported fields.", ex);
        }

        if (ws is null)
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile, $"Snapshot '{_filePath}' is empty.");

        if (ws.SchemaVersion != CurrentSchemaVersion)
            throw new DraftPersistenceException(DraftPersistenceError.UnknownSchemaVersion,
                $"Snapshot '{_filePath}' has schema version {ws.SchemaVersion}; this app supports {CurrentSchemaVersion}.");

        if (ws.Slots is null)
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile, $"Snapshot '{_filePath}' is missing its slots.");

        ValidateSnapshot(ws);
        return ws;
    }

    private static void ValidateSnapshot(DraftWorkspace ws)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in ws.Slots!)
        {
            ValidateCareerRecord(c);
            if (!ids.Add(c.CareerId.Value))
                throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                    $"Snapshot contains a duplicate career id '{c.CareerId.Value}'.");
        }

        if (ws.SelectedId is not null && !ids.Contains(ws.SelectedId))
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Snapshot selects unknown career id '{ws.SelectedId}'.");
    }

    private static void ValidateCareerRecord(DraftCareer c)
    {
        if (c.LicenseGrade != LicenseGrade.R)
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Career '{c.CareerId.Value}' has license grade {c.LicenseGrade}; the v1 draft only persists R.");
        if (c.Source != AiStrengthSource.Manual)
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Career '{c.CareerId.Value}' has AI source {c.Source}; the v1 draft only persists Manual.");
        if (c.LicenseScore != InitialLicenseScore)
            throw new DraftPersistenceException(DraftPersistenceError.CorruptFile,
                $"Career '{c.CareerId.Value}' has license score {c.LicenseScore}; the v1 draft only persists {InitialLicenseScore}.");
        NormalizeName(c.Name, DraftPersistenceError.CorruptFile);
        ValidateAiRange(c.InitialAiStrength, DraftPersistenceError.CorruptFile);
    }

    private static string NormalizeName(string? name, DraftPersistenceError onError)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new DraftPersistenceException(onError, "Career name must not be empty.");
        if (trimmed.Length > NameMaxLength)
            throw new DraftPersistenceException(onError, $"Career name must be at most {NameMaxLength} characters.");
        return trimmed;
    }

    private static void ValidateAiRange(int ai, DraftPersistenceError onError)
    {
        if (ai < AiStrengthMin || ai > AiStrengthMax)
            throw new DraftPersistenceException(onError,
                $"Initial AI strength must be between {AiStrengthMin} and {AiStrengthMax}.");
    }

    private static CareerId NewCareerId(DraftWorkspace ws)
    {
        var existing = new HashSet<string>(ws.Slots!.Select(c => c.CareerId.Value), StringComparer.Ordinal);
        while (true)
        {
            var id = new CareerId(Guid.NewGuid().ToString("N"));
            if (existing.Add(id.Value))
                return id;
        }
    }

    private static DraftCareer? FindSlot(DraftWorkspace ws, CareerId id)
    {
        foreach (var c in ws.Slots!)
            if (c.CareerId == id)
                return c;
        return null;
    }

    private async Task<T> MutateAsync<T>(CancellationToken ct, Func<DraftWorkspace, (DraftWorkspace Next, T Result)> mutate)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (await AcquireProcessLockAsync(ct).ConfigureAwait(false))
            {
                var ws = await ReadSnapshotAsync(ct).ConfigureAwait(false);
                var (next, result) = mutate(ws);
                ValidateSnapshot(next);
                await WriteSnapshotAsync(next, ct).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteSnapshotAsync(DraftWorkspace ws, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ws, _json);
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
            throw new DraftPersistenceException(DraftPersistenceError.WriteFailed,
                "Snapshot commit failed; the previous snapshot remains intact.", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// Promote the fully-written temp file to the live snapshot path atomically.
    /// The first ever write renames the temp into place (the target does not yet exist); subsequent
    /// writes use <see cref="File.Replace"/> and keep the previous snapshot as <c>.bak</c>. Both are
    /// atomic on same-volume filesystems — temp, target and backup share one directory, so
    /// same-volume is guaranteed. On a filesystem without atomic replace semantics (some
    /// network/exotic mounts), <see cref="File.Replace"/> throws <see cref="PlatformNotSupportedException"/>;
    /// this surfaces as <see cref="DraftPersistenceError.WriteFailed"/> and the previous snapshot
    /// stays intact.
    ///
    /// This is a virtual seam so tests can inject a deterministic commit failure (an interrupted
    /// write) without any persistent diagnostic surface.
    /// </summary>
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
                    throw new DraftPersistenceException(DraftPersistenceError.LockTimeout,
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

    private sealed class CareerIdJsonConverter : JsonConverter<CareerId>
    {
        public override CareerId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = reader.GetString();
            if (string.IsNullOrEmpty(value))
                throw new JsonException("CareerId must be a non-empty string.");
            return new CareerId(value);
        }

        public override void Write(Utf8JsonWriter writer, CareerId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.Value);
    }
}
