using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Facts;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Settlement.ResumeEvidence;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Persistence;

public enum OfficialPersistenceError
{
    UnknownSchemaVersion, CorruptFile, InvalidInput, LockTimeout, WriteFailed, Conflict
}

public sealed class OfficialPersistenceException : Exception
{
    public OfficialPersistenceError Error { get; }
    public OfficialPersistenceException(OfficialPersistenceError error, string message, Exception? inner = null)
        : base(message, inner) => Error = error;
}

/// <summary>
/// One snapshot per career under a single cross-process writer lock. Every read validates ALL
/// authoritative snapshots: a damaged other slot must never disappear from the entry gate.
/// Backups and orphan temp files are never silently promoted during startup.
/// </summary>
public partial class OfficialCareerStore
{
    public const int CurrentSchemaVersion = 2;
    internal const int LegacySchemaVersion = 1;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _lockTimeout;
    private readonly string _careersDirectory;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
        {
            Modifiers = { type =>
            {
                // This authored default is intentionally omitted on write. Keep its zero default
                // readable without weakening required members on other persisted models.
                if (type.Type == typeof(ExecutionProfile))
                    foreach (var property in type.Properties)
                        if (property.Name == "participantCountExpectation") property.IsRequired = false;
            } }
        },
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public string DirectoryPath { get; }
    public string LockFilePath => Path.Combine(DirectoryPath, "official-careers.lock");
    /// <summary>True only for the production default path; synthetic harnesses must refuse it.</summary>
    public bool IsDefaultDirectory { get; }

    internal static string DefaultDirectoryPath { get; } = NormalizeDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LMUPowerPack", "official"));

    public OfficialCareerStore(string? directory = null, TimeSpan? lockTimeout = null)
    {
        DirectoryPath = NormalizeDirectory(directory ?? DefaultDirectoryPath);
        IsDefaultDirectory = string.Equals(DirectoryPath, DefaultDirectoryPath, StringComparison.OrdinalIgnoreCase);
        _careersDirectory = Path.Combine(DirectoryPath, "careers");
        _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5);
        if (_lockTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lockTimeout));
    }

    // Hashing allows arbitrary domain IDs without path traversal or case-insensitive collisions.
    public string SnapshotPath(CareerId id)
    {
        RequireId(id.Value);
        return Path.Combine(_careersDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.Value))) + ".json");
    }

    public async Task<OfficialCareerSnapshot?> LoadAsync(CareerId id, CancellationToken ct = default)
    {
        RequireId(id.Value);
        return (await LoadAllAsync(ct).ConfigureAwait(false)).SingleOrDefault(s => s.Career.Id == id);
    }

    public Task<IReadOnlyList<OfficialCareerSnapshot>> LoadAllAsync(CancellationToken ct = default) =>
        UnderLockAsync(async () => (IReadOnlyList<OfficialCareerSnapshot>)await ReadAllAsync(ct).ConfigureAwait(false), ct);

    /// <summary>Explicit new formal career only; no draft import and no initial rewards.</summary>
    public Task<OfficialCareerSnapshot> CreateAsync(CareerId id, Ownership? confirmedOwnership = null,
        CancellationToken ct = default) => CreateCoreAsync(id, confirmedOwnership, synthetic: false, verified: null, ct);

    /// <summary>
    /// Create a formal career with an initial verified creation/admission envelope in the same
    /// atomic snapshot write. Internal so callers cannot mint persisted provenance.
    /// </summary>
    internal Task<OfficialCareerSnapshot> CreateWithVerifiedAsync(CareerId id,
        Ownership? confirmedOwnership, OfficialVerifiedState verified, CancellationToken ct = default,
        CareerEntry? entry = null) =>
        CreateCoreAsync(id, confirmedOwnership, synthetic: false, verified, ct, entry);

    /// <summary>
    /// Isolated synthetic fixture career. Internal so production callers cannot opt into the
    /// settlement harness by accident; the harness still validates the marker on every operation.
    /// </summary>
    internal Task<OfficialCareerSnapshot> CreateSyntheticAsync(CareerId id, Ownership? confirmedOwnership = null,
        CancellationToken ct = default) => CreateCoreAsync(id, confirmedOwnership, synthetic: true, verified: null, ct);

    private Task<OfficialCareerSnapshot> CreateCoreAsync(CareerId id, Ownership? confirmedOwnership,
        bool synthetic, OfficialVerifiedState? verified, CancellationToken ct, CareerEntry? entry = null)
    {
        RequireId(id.Value);
        return UnderLockAsync(async () =>
        {
            var all = await ReadAllAsync(ct).ConfigureAwait(false);
            if (all.Any(s => s.Career.Id == id))
                throw Error(OfficialPersistenceError.Conflict, "The formal career already exists.");
            var next = new OfficialCareerSnapshot
            {
                Career = confirmedOwnership is null
                    ? CareerState.CreateDraft(id, LicenseGrade.R)
                    : CareerState.Create(id, LicenseGrade.R, confirmedOwnership),
                Safety = SafetyState.New(),
                SyntheticFixture = synthetic,
                Verified = verified,
                Entry = entry
            };
            // Round-trip before returning so callers cannot mutate supplied ownership sets.
            next = Copy(next);
            ValidateAll(all.Append(next));
            await WriteAsync(next, ct).ConfigureAwait(false);
            return next;
        }, ct);
    }

    // Deliberately internal: UI/LMU callers cannot write arbitrary rewards or clear an active binding.
    internal Task<T> MutateAsync<T>(CareerId id, long? expectedRevision,
        Func<OfficialCareerSnapshot, IReadOnlyList<OfficialCareerSnapshot>, (OfficialCareerSnapshot Next, T Result)> mutate,
        CancellationToken ct) => UnderLockAsync(async () =>
    {
        var all = await ReadAllAsync(ct).ConfigureAwait(false);
        var current = all.SingleOrDefault(s => s.Career.Id == id)
            ?? throw Error(OfficialPersistenceError.InvalidInput, "The formal career does not exist.");
        if (expectedRevision is { } expected && current.Revision != expected)
            throw Error(OfficialPersistenceError.Conflict, "The formal career changed; reload before entering.");
        var (next, result) = mutate(current, all);
        if (ReferenceEquals(next, current)) return result;
        if (next.Career.Id != id || next.Revision != checked(current.Revision + 1))
            throw Error(OfficialPersistenceError.InvalidInput, "Mutation must preserve career identity and increment revision once.");
        next = Copy(next);
        ValidateAll(all.Where(s => s.Career.Id != id).Append(next));
        await WriteAsync(next, ct).ConfigureAwait(false);
        return result;
    }, ct);

    private static OfficialCareerSnapshot Copy(OfficialCareerSnapshot snapshot) =>
        JsonSerializer.Deserialize<OfficialCareerFile>(JsonSerializer.SerializeToUtf8Bytes(OfficialCareerFile.From(snapshot), Json), Json)!
            .ToSnapshot();

    internal static string ContentFingerprint(FrozenOfficialEvent content) =>
        PayloadFingerprint(content);

    internal static string PayloadFingerprint<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    private async Task<List<OfficialCareerSnapshot>> ReadAllAsync(CancellationToken ct)
    {
        var all = new List<OfficialCareerSnapshot>();
        var stage = "enumerating the formal careers directory";
        try
        {
            stage = "checking for an authoritative snapshot that only has a backup";
            foreach (var backup in Directory.EnumerateFiles(_careersDirectory, "*.json.bak"))
                if (!File.Exists(backup[..^4]))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"Authoritative snapshot is missing but its backup remains at stage 'checking backup': '{backup}'.");
            stage = "listing formal snapshot files";
            foreach (var path in Directory.EnumerateFiles(_careersDirectory, "*.json").Order(StringComparer.Ordinal))
            {
                stage = $"reading snapshot '{path}'";
                all.Add(await ReadSnapshotAsync(path, ct).ConfigureAwait(false));
            }
            stage = "validating all formal snapshots together";
            ValidateAll(all);
            return all;
        }
        catch (OfficialPersistenceException) { throw; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw Error(OfficialPersistenceError.CorruptFile,
                $"Formal snapshots cannot be safely read at stage '{stage}' in '{_careersDirectory}'; no state was reset.", ex);
        }
    }

    /// <summary>
    /// Reads one snapshot with the failing stage and exact file in every read/parse/mapping error.
    /// Validation failures also carry the career identity so a bad slot is never an anonymous error.
    /// </summary>
    private async Task<OfficialCareerSnapshot> ReadSnapshotAsync(string path, CancellationToken ct)
    {
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Error(OfficialPersistenceError.CorruptFile,
                $"Formal snapshot cannot be read at stage 'opening file': '{path}'.", ex);
        }

        OfficialCareerFile file;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            RejectDuplicateProperties(document.RootElement, path);
            if (!document.RootElement.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version))
                throw Error(OfficialPersistenceError.CorruptFile,
                    $"Missing schema version at stage 'reading schemaVersion': '{path}'.");
            if (version is not (LegacySchemaVersion or CurrentSchemaVersion))
                throw Error(OfficialPersistenceError.UnknownSchemaVersion,
                    $"Unsupported formal schema {version} at stage 'reading schemaVersion': '{path}'.");
            file = JsonSerializer.Deserialize<OfficialCareerFile>(bytes, Json)
                ?? throw Error(OfficialPersistenceError.CorruptFile,
                    $"Empty formal snapshot at stage 'deserializing': '{path}'.");
        }
        catch (OfficialPersistenceException) { throw; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw Error(OfficialPersistenceError.CorruptFile,
                $"Formal snapshot cannot be parsed at stage 'deserializing JSON': '{path}'.", ex);
        }

        OfficialCareerSnapshot snapshot;
        try { snapshot = file.ToSnapshot(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw Error(OfficialPersistenceError.CorruptFile,
                $"Formal snapshot cannot be mapped at stage 'building snapshot model': '{path}'.", ex);
        }

        try { ValidateAll([snapshot]); }
        catch (OfficialPersistenceException ex)
        {
            throw Error(ex.Error,
                $"Formal snapshot validation failed for career '{snapshot.Career.Id.Value}' at stage 'validating snapshot' in '{path}'. {ex.Message}",
                ex);
        }
        if (!string.Equals(path, SnapshotPath(snapshot.Career.Id), StringComparison.OrdinalIgnoreCase))
            throw Error(OfficialPersistenceError.CorruptFile,
                $"Snapshot filename does not match career identity at stage 'checking filename': '{path}' (career '{snapshot.Career.Id.Value}').");
        return snapshot;
    }

    private static void RejectDuplicateProperties(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw Error(OfficialPersistenceError.CorruptFile,
                        $"Duplicate snapshot field '{property.Name}' at stage 'parsing JSON': '{path}'.");
                RejectDuplicateProperties(property.Value, path);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item, path);
    }

    private async Task WriteAsync(OfficialCareerSnapshot snapshot, CancellationToken ct)
    {
        var target = SnapshotPath(snapshot.Career.Id);
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        var stage = "serializing snapshot";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(OfficialCareerFile.From(snapshot), Json);
            stage = "writing temporary snapshot";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            stage = "promoting snapshot";
            CommitSnapshot(temp, target, File.Exists(target));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw Error(OfficialPersistenceError.WriteFailed,
                $"Formal snapshot commit failed for career '{snapshot.Career.Id.Value}' revision {snapshot.Revision} " +
                $"at stage '{stage}': '{target}'; reload before retrying.", ex);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    protected virtual void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
    {
        if (targetExists) File.Replace(tempPath, targetPath, targetPath + ".bak");
        else File.Move(tempPath, targetPath);
    }

    private async Task<T> UnderLockAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try { Directory.CreateDirectory(_careersDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                throw Error(OfficialPersistenceError.WriteFailed,
                    $"The formal career store directory cannot be prepared at stage 'creating directory': '{_careersDirectory}'.", ex);
            }
            using var lease = await AcquireProcessLockAsync(ct).ConfigureAwait(false);
            return await action().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<FileStream> AcquireProcessLockAsync(CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex)
            {
                if (timer.Elapsed >= _lockTimeout)
                    throw Error(OfficialPersistenceError.LockTimeout,
                        $"Formal career writer lock timed out after {_lockTimeout.TotalMilliseconds:0} ms " +
                        $"at stage 'acquiring cross-process lock': '{LockFilePath}'.", ex);
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw Error(OfficialPersistenceError.WriteFailed,
                    $"The formal career writer lock cannot be opened at stage 'acquiring cross-process lock': '{LockFilePath}'.", ex);
            }
        }
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void RequireId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw Error(OfficialPersistenceError.InvalidInput, "CareerId is required.");
    }

    private static OfficialPersistenceException Error(OfficialPersistenceError error, string message, Exception? inner = null) =>
        new(error, message, inner);
}
