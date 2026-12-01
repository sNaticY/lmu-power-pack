#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Persistence;

/// <summary>
/// Archives LMU result XML into the app's own evidence directory, outside the game install.
/// <para>
/// Fail-closed archive before any run state advance: the exact source bytes are re-read, re-hashed
/// against the recorded SHA-256, and re-parsed. A missing, changed, or unparseable source throws
/// <see cref="LmuPersistenceException"/> with <see cref="LmuPersistenceError.EvidenceMismatch"/>
/// rather than recording an archive whose bytes cannot be reproduced.
/// </para>
/// <para>
/// Archive filenames embed the content hash, so the same bytes are idempotent across sessions and
/// restarts (file-fingerprint dedup): re-archiving identical content returns the existing path.
/// </para>
/// </summary>
public class LmuEvidenceStore
{
    private readonly string _evidenceDirectory;

    public string EvidenceDirectory => _evidenceDirectory;
    /// <summary>True only for the production default base directory; synthetic harnesses refuse it.</summary>
    public bool UsesDefaultDirectory { get; }

    internal static string DefaultBaseDirectory => DefaultDirectory();

    public LmuEvidenceStore(string? baseDirectory = null)
    {
        var root = NormalizeDirectory(baseDirectory ?? DefaultBaseDirectory);
        UsesDefaultDirectory = string.Equals(root, NormalizeDirectory(DefaultBaseDirectory),
            StringComparison.OrdinalIgnoreCase);
        _evidenceDirectory = Path.Combine(root, "evidence");
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>Canonical archive path for content that was archived under a technical run id.</summary>
    internal string ArchivePathFor(string runId, string sha256) =>
        Path.Combine(_evidenceDirectory, Sanitize(runId), sha256.ToLowerInvariant() + ".xml");

    /// <summary>
    /// Archives the given evidence's exact source bytes under <c>evidence/&lt;runId&gt;/</c>, after
    /// hash-match + reparse. Returns the archived provenance. Idempotent for identical content.
    /// </summary>
    public async Task<LmuArchivedEvidence> ArchiveAsync(string runId, LmuEvidenceFile evidence, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(runId))
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "runId is required.");
        if (evidence is null)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "evidence is required.");

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(evidence.Path, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Evidence source '{evidence.Path}' no longer exists; cannot archive.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Evidence source '{evidence.Path}' could not be read.", ex);
        }

        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(hash, evidence.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Evidence source '{evidence.Path}' changed: hash {hash} does not match the recorded {evidence.Sha256}.");

        if (bytes.LongLength != evidence.Length)
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Evidence source '{evidence.Path}' changed: length {bytes.LongLength} does not match the recorded {evidence.Length}.");

        // Re-parse the exact bytes (BOM-aware) to confirm they are still a valid result document.
        try
        {
            LmuResultParser.Parse(bytes);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or ArgumentException or OverflowException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Evidence source '{evidence.Path}' no longer parses as an LMU result file.", ex);
        }

        var runDir = Path.Combine(_evidenceDirectory, Sanitize(runId));
        Directory.CreateDirectory(runDir);
        var fileName = evidence.Sha256.ToLowerInvariant() + ".xml";
        var archivePath = Path.Combine(runDir, fileName);

        // Idempotent dedup: when the archive already exists, verify its bytes (length + hash)
        // before trusting it — never skip on presence alone.
        if (File.Exists(archivePath))
            return await VerifyArchiveAsync(archivePath, evidence).ConfigureAwait(false);

        // Atomic promote: write to a temp file, flush to disk, then move into place so a crash
        // mid-write never leaves a partial archive under the canonical name.
        var tempPath = archivePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            CommitArchive(tempPath, archivePath, File.Exists(archivePath));
        }
        finally
        {
            TryDelete(tempPath);
        }

        // Verify the promoted bytes so the returned provenance is about what is actually on disk.
        return await VerifyArchiveAsync(archivePath, evidence).ConfigureAwait(false);
    }

    /// <summary>
    /// Verifies the already-archived evidence on disk against its recorded hash and length,
    /// independently of the original game file. Called when resuming past an already-collected
    /// session so a skip is never taken on the archive path's presence alone: the bytes are
    /// re-read, re-hashed, and length-checked.
    /// </summary>
    public async Task VerifyAsync(LmuArchivedEvidence archived, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (archived is null)
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "archived evidence is required.");
        if (string.IsNullOrWhiteSpace(archived.ArchivedPath) || string.IsNullOrWhiteSpace(archived.Sha256))
            throw new LmuPersistenceException(LmuPersistenceError.InvalidInput, "archived evidence is incomplete.");

        await ReadVerifiedArchiveAsync(archived.ArchivedPath, archived.Sha256, archived.Length, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-read/hash/length-check/reparse exactly one archive. The lease disallows writes/deletes
    /// while a review is evaluated and committed (Windows file-sharing contract). This does not
    /// establish session finality or safety facts. Caller MUST dispose the returned lease.
    /// </summary>
    public async Task<LmuVerifiedArchive> OpenVerifiedAsync(LmuArchivedEvidence archived, CancellationToken ct = default)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(archived.ArchivedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            var bytes = buffer.ToArray();
            if (bytes.LongLength != archived.Length
                || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), archived.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch, "Archived evidence hash or length changed.");
            var xml = LmuResultParser.ReadXml(bytes);
            var parsed = LmuResultParser.Parse(xml);
            return new LmuVerifiedArchive(stream, xml, parsed);
        }
        catch (Exception ex)
        {
            stream?.Dispose();
            if (ex is OperationCanceledException or LmuPersistenceException) throw;
            if (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or FormatException or ArgumentException or OverflowException)
                throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch, "Archived evidence cannot be read and reparsed.", ex);
            throw;
        }
    }

    /// <summary>Virtual seam so tests can inject a deterministic commit failure.</summary>
    protected virtual void CommitArchive(string tempPath, string archivePath, bool targetExists)
    {
        if (!targetExists)
        {
            File.Move(tempPath, archivePath);
        }
        else
        {
            // Another writer promoted the same content first; replace with the identical bytes.
            File.Replace(tempPath, archivePath, null);
        }
    }

    private static async Task<LmuArchivedEvidence> VerifyArchiveAsync(string archivePath, LmuEvidenceFile evidence)
    {
        await ReadVerifiedArchiveAsync(archivePath, evidence.Sha256, evidence.Length, CancellationToken.None).ConfigureAwait(false);
        return new LmuArchivedEvidence(
            ArchivedPath: archivePath,
            SourcePath: evidence.Path,
            Sha256: evidence.Sha256,
            Length: evidence.Length,
            ArchivedAtUtc: DateTime.UtcNow);
    }

    private static async Task<byte[]> ReadVerifiedArchiveAsync(string archivePath, string sha256, long length, CancellationToken ct)
    {
        byte[] archived;
        try
        {
            archived = await File.ReadAllBytesAsync(archivePath, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Archived evidence '{archivePath}' no longer exists.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Archived evidence '{archivePath}' could not be read.", ex);
        }

        var hash = Convert.ToHexString(SHA256.HashData(archived));
        if (!string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Archived evidence '{archivePath}' no longer matches the recorded hash {sha256}.");

        if (archived.LongLength != length)
            throw new LmuPersistenceException(LmuPersistenceError.EvidenceMismatch,
                $"Archived evidence '{archivePath}' has length {archived.LongLength}, expected {length}.");

        return archived;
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

    private static string Sanitize(string runId) => Path.GetInvalidFileNameChars().Length == 0
        ? runId
        : string.Concat(runId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static string DefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }
}

public sealed class LmuVerifiedArchive : IDisposable
{
    private readonly FileStream _stream;
    internal LmuVerifiedArchive(FileStream stream, XDocument xml, LmuResultDocument parsed)
    { _stream = stream; Xml = xml; Parsed = parsed; }
    public XDocument Xml { get; }
    public LmuResultDocument Parsed { get; }
    public void Dispose() => _stream.Dispose();
}
