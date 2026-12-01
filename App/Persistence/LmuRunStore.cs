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
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Durable store for the single current LMU automation run (<c>lmu-run.json</c>). There is at most
/// one active run at a time; the store holds the latest run so the coordinator can detect a
/// duplicate active run — including one left behind by a prior process (Interrupted) — and resume
/// monitoring without re-running setup. Mirrors the <see cref="Gt3SelectionStore"/> durability
/// contract: temp file + flush + atomic promote with a <c>.bak</c>, an exclusive <c>.lock</c> plus
/// in-process <see cref="SemaphoreSlim"/>, and fail-closed on corrupt/unknown-schema files.
/// </summary>
public class LmuRunStore
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultFileName = "lmu-run.json";

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

    private readonly string _directory;
    private readonly string _filePath;
    private readonly string _lockFilePath;
    private readonly string _backupPath;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json;

    public string DirectoryPath => _directory;
    public string FilePath => _filePath;

    public LmuRunStore(string? directory = null, string? fileName = null, TimeSpan? lockTimeout = null)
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
    }

    /// <summary>Loads the current run, or null when none exists. Fail-closed on corrupt/unknown schema.</summary>
    public virtual async Task<LmuRun?> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadRunAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Durably persists the run (create or update).</summary>
    public async Task SaveAsync(LmuRun run, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (run is null)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "run is required.");

        Validate(run);

        await MutateAsync(ct, _ =>
        {
            var next = run with { SchemaVersion = CurrentSchemaVersion };
            return (next, next);
        }).ConfigureAwait(false);
    }

    /// <summary>Repairs only the exact previewed latest-run copy. Never replaces a newer run.</summary>
    internal Task RestoreNativeCopyAsync(LmuRun restored, string expectedFingerprint, CancellationToken ct) =>
        MutateAsync(ct, current =>
        {
            if (OfficialCareerStore.PayloadFingerprint(current) == OfficialCareerStore.PayloadFingerprint(restored))
                return (current, true);
            if (OfficialCareerStore.PayloadFingerprint(current) != expectedFingerprint)
                throw new LmuPersistenceException(LmuPersistenceError.InvalidInput,
                    "The latest run changed after confirmation; no run was replaced.");
            return (restored, true);
        });

    internal Task ReleaseClosedAttemptAsync(string runId, CancellationToken ct) => MutateAsync(ct, current =>
    {
        if (current is null || current.RunId != runId || !current.IsUnresolved) return (current, false);
        return (current with { Status = LmuRunStatus.Abandoned,
            Detail = "Attempt closed without further settlement; original results are preserved in career history." }, true);
    });

    internal async Task DiscardFailedRunAsync(string runId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var processLock = await AcquireProcessLockAsync(ct).ConfigureAwait(false);
            var current = await ReadRunAsync(ct).ConfigureAwait(false);
            if (current?.RunId != runId || current.Sessions.Any(session => session.Evidence is not null || session.Result is not null)) return;
            File.Delete(_filePath);
            File.Delete(_backupPath);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Clears the current run (e.g. after review/abandon), deleting the file so LoadAsync returns null.</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (await AcquireProcessLockAsync(ct).ConfigureAwait(false))
            {
                TryDelete(_filePath);
                TryDelete(_backupPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string DefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }

    private async Task<LmuRun?> ReadRunAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return null;

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_filePath, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                $"Run file '{_filePath}' could not be read.", ex);
        }

        LmuRun? run;
        try
        {
            run = JsonSerializer.Deserialize<LmuRun>(bytes, _json);
        }
        catch (JsonException ex)
        {
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                $"Run file '{_filePath}' is malformed or contains unsupported fields.", ex);
        }

        if (run is null)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, $"Run file '{_filePath}' is empty.");

        if (run.SchemaVersion != CurrentSchemaVersion)
            throw new LmuPersistenceException(LmuPersistenceError.UnknownSchemaVersion,
                $"Run file '{_filePath}' has schema version {run.SchemaVersion}; this app supports {CurrentSchemaVersion}.");

        Validate(run);
        return run;
    }

    private static void Validate(LmuRun run)
    {
        if (string.IsNullOrWhiteSpace(run.RunId))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Run id must not be empty.");
        if (run.NativeSessionId is <= 0)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Invalid native weekend identity.");
        if (run.NativeLoadWindow is { } window && (run.NativeSessionId is null
            || window.StartedAtUtc == default || window.StartedAtUtc.Kind != DateTimeKind.Utc
            || window.CompletedAtUtc.Kind != DateTimeKind.Utc || window.CompletedAtUtc < window.StartedAtUtc))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Invalid native weekend load association.");

        if (!Enum.IsDefined(run.Status))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, $"Unknown run status '{run.Status}'.");

        if (run.Request is null)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Run request is missing.");
        if (run.Request.Rules is { IsValid: false })
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Invalid authored race rules.");

        if (string.IsNullOrWhiteSpace(run.Request.Season)
            || string.IsNullOrWhiteSpace(run.Request.TrackAssetId)
            || string.IsNullOrWhiteSpace(run.Request.CarAssetId))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run request is missing season/track/car.");

        // An empty weekend cannot capture anything: the requested session list must be present,
        // meaningful (defined kind, positive length) and free of duplicate kinds.
        if (run.Request.Sessions is null || run.Request.Sessions.Count == 0)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run request must name at least one session.");

        var seenKinds = new HashSet<SessionKind>();
        foreach (var session in run.Request.Sessions)
        {
            if (session is null)
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    "Run request contains a null session.");
            if (!Enum.IsDefined(session.Kind))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    $"Unknown requested session kind '{session.Kind}'.");
            if (!seenKinds.Add(session.Kind))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    $"Requested session kind '{session.Kind}' is duplicated.");
            if (session.Length <= TimeSpan.Zero)
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    "Requested session length must be positive.");
        }

        // Names: grid-filter names and resolved track names must be present and non-blank.
        if (run.Request.GridClasses is null || run.Request.GridClasses.Count == 0)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run request must name at least one grid class.");
        if (run.Request.GridClasses.Any(string.IsNullOrWhiteSpace))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Grid filter names must not contain null or blank entries.");
        if (run.ExpectedTrackNames is null)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run expected track names are missing.");
        if (run.ExpectedTrackNames.Any(string.IsNullOrWhiteSpace))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Expected track names must not contain null or blank entries.");

        // Meaningful UTC timestamps: neither may be the unset default, and both must be UTC.
        if (run.CreatedAtUtc == default || run.CreatedAtUtc.Kind != DateTimeKind.Utc)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run CreatedAtUtc must be a meaningful UTC instant.");
        if (run.NotBeforeUtc == default || run.NotBeforeUtc.Kind != DateTimeKind.Utc)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run NotBeforeUtc must be a meaningful UTC instant.");

        // Frozen paths: any present path must be fully qualified (an absolute path including its
        // root/drive), and a resumable run must carry a frozen, consistent install directory +
        // results root. Path.IsPathRooted is NOT enough: it accepts drive-relative ("C:LMU") and
        // root-relative ("\LMU") strings that are not identity.
        if (!string.IsNullOrWhiteSpace(run.InstallDirectory) && !Path.IsPathFullyQualified(run.InstallDirectory))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run install directory must be a fully qualified path.");
        if (!string.IsNullOrWhiteSpace(run.ResultsRoot) && !Path.IsPathFullyQualified(run.ResultsRoot))
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                "Run results root must be a fully qualified path.");

        if (run.Status is LmuRunStatus.AwaitingResult or LmuRunStatus.Interrupted)
        {
            if (string.IsNullOrWhiteSpace(run.InstallDirectory) || string.IsNullOrWhiteSpace(run.ResultsRoot))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    "A resumable run must freeze its install directory and results root.");
            var expectedRoot = LmuResultWatcher.ResultsDirectoryFor(run.InstallDirectory);
            if (!string.Equals(Path.GetFullPath(run.ResultsRoot), Path.GetFullPath(expectedRoot), StringComparison.OrdinalIgnoreCase))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                    "Run results root is inconsistent with its install directory.");
        }

        if (run.Sessions is null)
            throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, "Run sessions are missing.");

        foreach (var s in run.Sessions)
        {
            if (!Enum.IsDefined(s.Kind))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, $"Unknown session kind '{s.Kind}'.");
            if (!Enum.IsDefined(s.Status))
                throw new LmuPersistenceException(LmuPersistenceError.CorruptFile, $"Unknown session status '{s.Status}'.");

            // Complete evidence: a collected session must carry a mapped result and archived
            // provenance (path + hash + length), or it cannot be trusted.
            if (s.Status == LmuRunSessionStatus.Collected)
            {
                if (run.NativeSessionId is { } native && (s.Evidence?.NativeSessionId != native
                    || s.Evidence.NativeLoadTimestamp is null))
                    throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                        "Collected evidence is not associated with the bound native weekend.");
                if (s.Evidence is null
                    || string.IsNullOrWhiteSpace(s.Evidence.ArchivedPath)
                    || string.IsNullOrWhiteSpace(s.Evidence.Sha256)
                    || s.Evidence.Length <= 0)
                    throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                        "A collected session must carry complete archived evidence.");
                if (s.Result is null)
                    throw new LmuPersistenceException(LmuPersistenceError.CorruptFile,
                        "A collected session must carry a mapped result.");
            }
        }
    }

    private async Task<T> MutateAsync<T>(CancellationToken ct, Func<LmuRun?, (LmuRun? Next, T Result)> mutate)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (await AcquireProcessLockAsync(ct).ConfigureAwait(false))
            {
                var run = await ReadRunAsync(ct).ConfigureAwait(false);
                var (next, result) = mutate(run);
                if (ReferenceEquals(next, run)) return result;
                if (next is not null)
                    Validate(next);
                await WriteRunAsync(next, ct).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteRunAsync(LmuRun? run, CancellationToken ct)
    {
        var bytes = run is null ? "null"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(run, _json);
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
                "Run commit failed; the previous run remains intact.", ex);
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
