#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Persistence;

/// <summary>Class of failure reported by <see cref="Gt3PersistenceException"/>.</summary>
public enum Gt3PersistenceError
{
    /// <summary>The selection file's schema version is not one this app understands.</summary>
    UnknownSchemaVersion,

    /// <summary>The selection file is malformed or structurally invalid (unknown car id, etc.).</summary>
    CorruptFile,

    /// <summary>An API argument was invalid (unknown GT3 car id). No file was written.</summary>
    InvalidInput,

    /// <summary>The cross-process writer lock could not be acquired within the timeout.</summary>
    LockTimeout,

    /// <summary>A write could not be durably committed; the previous selection remains intact.</summary>
    WriteFailed
}

/// <summary>
/// Raised when a GT3 selection operation cannot be completed.
///
/// Callers must treat <see cref="Gt3PersistenceError.CorruptFile"/> and
/// <see cref="Gt3PersistenceError.UnknownSchemaVersion"/> as "do not reset, do not overwrite":
/// surface the condition to the user and preserve the file on disk.
/// </summary>
public sealed class Gt3PersistenceException : Exception
{
    public Gt3PersistenceError Error { get; }

    public Gt3PersistenceException(Gt3PersistenceError error, string message)
        : base(message) => Error = error;

    public Gt3PersistenceException(Gt3PersistenceError error, string message, Exception inner)
        : base(message, inner) => Error = error;
}

/// <summary>
/// Public view of the persisted GT3 preference. Carries only the selected car id and the schema
/// version — ownership is never persisted (see <see cref="Gt3SelectionStore"/>).
/// </summary>
public sealed record Gt3Selection
{
    public int SchemaVersion { get; init; }

    /// <summary>The selected GT3 car id, or null when none is selected.</summary>
    public Gt3CarId? SelectedCarId { get; init; }

    public static Gt3Selection Empty(int schemaVersion) => new()
    {
        SchemaVersion = schemaVersion,
        SelectedCarId = null
    };
}

/// <summary>On-disk shape. The selected car id is a plain string, mirroring the draft store's
/// selection convention and keeping the JSON independent of domain types.</summary>
internal sealed record Gt3SelectionFile
{
    public int SchemaVersion { get; init; }
    public string? SelectedCarId { get; init; }
}

/// <summary>
/// Durable store for the GT3 car selection, kept in its own preferences file separate from the
/// draft career snapshot (<c>careers.draft.json</c>).
///
/// Contract for the UI / composition root:
/// - The selected car id is a single app-global value across all career slots (it is not stored
///   per slot).
/// - <see cref="LoadAsync"/> returns the current selection (or an empty selection when no file
///   exists), <see cref="SelectAsync"/> persists a new selection, <see cref="ClearAsync"/> clears
///   it.
/// - The store validates that the id is a known GT3 catalog id, but does NOT persist ownership:
///   it only records "the player selected car X". Ownership enforcement ("select only what you
///   own") belongs to the domain selection service and must be checked before persisting.
/// - The default directory is <c>%LocalAppData%\LMUPowerPack</c>. Inject a directory (tests use
///   an approved local temp dir) to relocate.
///
/// Durability / fail-closed:
/// - A mutation serializes, writes a temp file in the same directory, flushes to disk
///   (<c>Flush(true)</c>), then atomically promotes it (rename on first write,
///   <c>File.Replace</c> with a <c>.bak</c> afterwards). A failed commit leaves the previous
///   selection intact and surfaces <see cref="Gt3PersistenceError.WriteFailed"/>.
/// - A single writer is enforced with an exclusive <c>.lock</c> file and a local
///   <see cref="SemaphoreSlim"/>.
/// - Corrupt or unknown-schema files fail safely: <see cref="LoadAsync"/> throws
///   <see cref="Gt3PersistenceException"/> and never silently resets or overwrites the file.
/// </summary>
public class Gt3SelectionStore
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultFileName = "gt3-selection.json";

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    private readonly string _directory;
    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly string _backupPath;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json;

    public string DirectoryPath => _directory;

    /// <summary>Resolved path of the selection file this store reads and writes.</summary>
    public string FilePath => _filePath;

    public Gt3SelectionStore(string? directory = null, string? fileName = null, TimeSpan? lockTimeout = null)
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

    /// <summary>
    /// Loads the current selection. Returns an empty selection when no file exists yet, and
    /// throws <see cref="Gt3PersistenceException"/> for corrupt or unknown-schema files (without
    /// modifying them).
    /// </summary>
    public async Task<Gt3Selection> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var file = await ReadFileAsync(ct).ConfigureAwait(false);
        return file.SelectedCarId is null
            ? Gt3Selection.Empty(file.SchemaVersion)
            : new Gt3Selection { SchemaVersion = file.SchemaVersion, SelectedCarId = new Gt3CarId(file.SelectedCarId) };
    }

    /// <summary>
    /// Persists the selected car and durably commits it. The id must be a known catalog car;
    /// otherwise <see cref="Gt3PersistenceError.InvalidInput"/> is thrown and nothing is written.
    /// Ownership is the caller's (selection service) responsibility.
    /// </summary>
    public async Task<Gt3Car> SelectAsync(Gt3CarId carId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var car = Gt3Catalog.TryGet(carId)
            ?? throw new Gt3PersistenceException(Gt3PersistenceError.InvalidInput,
                $"Unknown GT3 car id '{carId.Value}'.");

        await MutateAsync(ct, f => (f with { SchemaVersion = CurrentSchemaVersion, SelectedCarId = carId.Value }, car))
            .ConfigureAwait(false);
        return car;
    }

    /// <summary>Clears the selection (no selected car) and durably commits it.</summary>
    public async Task<Gt3Selection> ClearAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var empty = Gt3Selection.Empty(CurrentSchemaVersion);
        await MutateAsync(ct, f => (f with { SchemaVersion = CurrentSchemaVersion, SelectedCarId = null }, empty))
            .ConfigureAwait(false);
        return empty;
    }

    private static string DefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }

    private async Task<Gt3SelectionFile> ReadFileAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return new Gt3SelectionFile { SchemaVersion = CurrentSchemaVersion, SelectedCarId = null };

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_filePath, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new Gt3SelectionFile { SchemaVersion = CurrentSchemaVersion, SelectedCarId = null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new Gt3PersistenceException(Gt3PersistenceError.CorruptFile,
                $"Selection file '{_filePath}' could not be read.", ex);
        }

        return ParseAndValidate(bytes);
    }

    private Gt3SelectionFile ParseAndValidate(byte[] bytes)
    {
        Gt3SelectionFile? file;
        try
        {
            file = JsonSerializer.Deserialize<Gt3SelectionFile>(bytes, _json);
        }
        catch (JsonException ex)
        {
            throw new Gt3PersistenceException(Gt3PersistenceError.CorruptFile,
                $"Selection file '{_filePath}' is malformed or contains unsupported fields.", ex);
        }

        if (file is null)
            throw new Gt3PersistenceException(Gt3PersistenceError.CorruptFile,
                $"Selection file '{_filePath}' is empty.");

        if (file.SchemaVersion != CurrentSchemaVersion)
            throw new Gt3PersistenceException(Gt3PersistenceError.UnknownSchemaVersion,
                $"Selection file '{_filePath}' has schema version {file.SchemaVersion}; this app supports {CurrentSchemaVersion}.");

        if (file.SelectedCarId is not null && !Gt3Catalog.IsKnown(new Gt3CarId(file.SelectedCarId)))
            throw new Gt3PersistenceException(Gt3PersistenceError.CorruptFile,
                $"Selection file '{_filePath}' selects unknown GT3 car id '{file.SelectedCarId}'.");

        return file;
    }

    private async Task<T> MutateAsync<T>(CancellationToken ct, Func<Gt3SelectionFile, (Gt3SelectionFile Next, T Result)> mutate)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (await AcquireProcessLockAsync(ct).ConfigureAwait(false))
            {
                var file = await ReadFileAsync(ct).ConfigureAwait(false);
                var (next, result) = mutate(file);
                ValidateFile(next);
                await WriteFileAsync(next, ct).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ValidateFile(Gt3SelectionFile file)
    {
        if (file.SelectedCarId is not null && !Gt3Catalog.IsKnown(new Gt3CarId(file.SelectedCarId)))
            throw new Gt3PersistenceException(Gt3PersistenceError.InvalidInput,
                $"Unknown GT3 car id '{file.SelectedCarId}'.");
    }

    private async Task WriteFileAsync(Gt3SelectionFile file, CancellationToken ct)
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
            throw new Gt3PersistenceException(Gt3PersistenceError.WriteFailed,
                "Selection commit failed; the previous selection remains intact.", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// Promote the fully-written temp file to the live path atomically. First write renames;
    /// subsequent writes use <see cref="File.Replace"/> keeping the previous file as <c>.bak</c>.
    /// Virtual seam so tests can inject a deterministic commit failure.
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
                    throw new Gt3PersistenceException(Gt3PersistenceError.LockTimeout,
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
