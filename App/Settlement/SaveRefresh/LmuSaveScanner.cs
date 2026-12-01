using System.Collections.Immutable;
using System.Security;
using System.Security.Cryptography;

namespace LMUPowerPack.Settlement.SaveRefresh;

/// <summary>Read-only seam so scanner failure/concurrency paths are testable without OS permissions.</summary>
internal interface ILmuSaveFileSystem
{
    bool DirectoryExists(string path);
    bool FileExists(string path);
    FileAttributes GetAttributes(string path);
    DateTime GetLastWriteTimeUtc(string path);
    long GetFileLength(string path);
    string[] GetFiles(string path);
    string[] GetDirectories(string path);
    byte[] ReadAllBytes(string path, int maxBytes);
}

/// <summary>Raised by a bounded read before an oversized save can be fully materialized.</summary>
internal sealed class LmuSaveFileReadLimitException : IOException
{
    internal LmuSaveFileReadLimitException(string path, int maxBytes)
        : base($"'{path}' exceeds the {maxBytes}-byte read budget.")
    {
    }
}

internal sealed class PhysicalLmuSaveFileSystem : ILmuSaveFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool FileExists(string path) => File.Exists(path);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);
    public long GetFileLength(string path) => new FileInfo(path).Length;
    public string[] GetFiles(string path) => Directory.GetFiles(path, "*", SearchOption.TopDirectoryOnly);
    public string[] GetDirectories(string path) => Directory.GetDirectories(path, "*", SearchOption.TopDirectoryOnly);

    public byte[] ReadAllBytes(string path, int maxBytes)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        var allowed = (long)maxBytes + 1;
        while (memory.Length < allowed)
        {
            var toRead = (int)Math.Min(buffer.Length, allowed - memory.Length);
            var read = stream.Read(buffer, 0, toRead);
            if (read == 0)
                break;
            memory.Write(buffer, 0, read);
        }
        if (memory.Length > maxBytes)
            throw new LmuSaveFileReadLimitException(path, maxBytes);
        return memory.ToArray();
    }
}

/// <summary>
/// Explicit-root, read-only scanner for the two known save categories. It never recurses into
/// the game installation and treats missing/inaccessible/changed sets as incomplete, not empty.
/// </summary>
internal static class LmuSaveScanner
{
    internal const string RaceWeekendDirectory = "Race Weekend Saves";
    internal const string BackupDirectory = "Backup Saves";

    internal static LmuSaveScanResult Scan(string saveRoot) =>
        Scan(saveRoot, new PhysicalLmuSaveFileSystem(), static () => DateTimeOffset.UtcNow);

    internal static LmuSaveScanResult Scan(
        string saveRoot, ILmuSaveFileSystem fileSystem, Func<DateTimeOffset> utcNow)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(utcNow);

        var scannedAt = utcNow().ToUniversalTime();
        var globalIssues = new List<LmuSaveIssue>();
        var entries = ImmutableArray.CreateBuilder<LmuSaveEntry>();

        if (string.IsNullOrWhiteSpace(saveRoot))
        {
            Add(globalIssues, LmuSaveIssueKind.MissingRoot, "root", "save root is required");
            return Result(string.Empty, scannedAt, scannedAt, entries, globalIssues);
        }

        string root;
        try
        {
            root = Path.GetFullPath(saveRoot);
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            Add(globalIssues, LmuSaveIssueKind.MissingRoot, saveRoot, exception.Message);
            return Result(saveRoot, scannedAt, scannedAt, entries, globalIssues);
        }

        try
        {
            if (!fileSystem.DirectoryExists(root))
            {
                Add(globalIssues, LmuSaveIssueKind.MissingRoot, root, "save root does not exist");
                return Result(root, scannedAt, scannedAt, entries, globalIssues);
            }
            if (IsReparsePoint(fileSystem.GetAttributes(root)))
            {
                Add(globalIssues, LmuSaveIssueKind.ReparsePoint, root, "save root is a reparse point");
                return Result(root, scannedAt, scannedAt, entries, globalIssues);
            }
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            Add(globalIssues, exception is UnauthorizedAccessException
                    ? LmuSaveIssueKind.AccessDenied
                    : LmuSaveIssueKind.IoError,
                root, exception.Message);
            return Result(root, scannedAt, scannedAt, entries, globalIssues);
        }

        foreach (var (category, directory) in Categories())
        {
            var categoryPath = Path.Combine(root, directory);
            try
            {
                if (!fileSystem.DirectoryExists(categoryPath))
                {
                    Add(globalIssues,
                        fileSystem.FileExists(categoryPath)
                            ? LmuSaveIssueKind.CategoryNotDirectory
                            : LmuSaveIssueKind.MissingCategory,
                        categoryPath, $"{directory} is missing or not a directory");
                    continue;
                }
                if (IsReparsePoint(fileSystem.GetAttributes(categoryPath)))
                {
                    Add(globalIssues, LmuSaveIssueKind.ReparsePoint, categoryPath,
                        $"{directory} is a reparse point");
                    continue;
                }

                var directories = fileSystem.GetDirectories(categoryPath);
                if (directories.Length > 0)
                {
                    Add(globalIssues, LmuSaveIssueKind.UnexpectedDirectoryEntry, categoryPath,
                        $"{directories.Length} subdirectories not traversed");
                }

                var files = fileSystem.GetFiles(categoryPath)
                    .Where(path => string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (var file in files)
                    entries.Add(ScanFile(file, category, fileSystem));
            }
            catch (Exception exception) when (IsIoException(exception))
            {
                Add(globalIssues, exception is UnauthorizedAccessException
                        ? LmuSaveIssueKind.AccessDenied
                        : LmuSaveIssueKind.IoError,
                    categoryPath, exception.Message);
            }
        }

        VerifySetStable(root, entries, fileSystem, globalIssues);
        var completedAt = utcNow().ToUniversalTime();
        if (completedAt < scannedAt)
            completedAt = scannedAt;
        return Result(root, scannedAt, completedAt, entries, globalIssues);
    }

    internal static bool IsSameSet(LmuSaveScanResult left, LmuSaveScanResult right) =>
        left is not null && right is not null
        && string.Equals(left.RootPath, right.RootPath, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.SetDigest, right.SetDigest, StringComparison.Ordinal);

    internal static bool TryCreateBaseline(
        LmuSaveScanResult scan,
        out LmuSaveBaseline? baseline,
        out ImmutableArray<LmuSaveIssue> issues)
    {
        var found = new List<LmuSaveIssue>();
        baseline = null;
        if (scan is null)
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, "baseline", "scan is required"));
            issues = found.ToImmutableArray();
            return false;
        }
        if (!scan.IsComplete)
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, scan.RootPath, $"scan status {scan.Status}"));
            issues = found.ToImmutableArray();
            return false;
        }
        if (scan.CompletedAtUtc == default)
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, scan.RootPath, "missing UTC timestamp"));
            issues = found.ToImmutableArray();
            return false;
        }
        if (scan.CompletedAtUtc < scan.ScannedAtUtc)
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, scan.RootPath, "scan window is inverted"));
            issues = found.ToImmutableArray();
            return false;
        }
        if (string.IsNullOrWhiteSpace(scan.RootPath) || string.IsNullOrWhiteSpace(scan.SetDigest))
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, scan.RootPath, "root or set digest missing"));
            issues = found.ToImmutableArray();
            return false;
        }
        if (scan.Entries
            .GroupBy(entry => (entry.Category, entry.Name), new CategoryNameComparer())
            .Any(group => group.Count() > 1))
        {
            found.Add(new(LmuSaveIssueKind.IncompleteBaseline, scan.RootPath, "duplicate baseline entries"));
            issues = found.ToImmutableArray();
            return false;
        }

        var entries = scan.Entries
            .Select(entry => new LmuSaveBaselineEntry(
                entry.Name, entry.Category, entry.AbsolutePath, entry.Sha256, entry.Length,
                entry.LastWriteTimeUtc.ToUniversalTime()))
            .ToImmutableArray();
        baseline = new LmuSaveBaseline(
            scan.RootPath,
            scan.CompletedAtUtc.ToUniversalTime(),
            entries,
            scan.SetDigest,
            LmuSaveVersions.RulesVersion);
        issues = ImmutableArray<LmuSaveIssue>.Empty;
        return true;
    }

    private static LmuSaveEntry ScanFile(
        string file, LmuSaveCategory category, ILmuSaveFileSystem fileSystem)
    {
        var name = Path.GetFileName(file);
        var absolutePath = SafeFullPath(file);
        var issues = new List<LmuSaveIssue>();
        var hash = string.Empty;
        var length = 0L;
        var lastWrite = default(DateTimeOffset);
        LmuSaveObservation? save = null;

        try
        {
            if (IsReparsePoint(fileSystem.GetAttributes(file)))
            {
                Add(issues, LmuSaveIssueKind.ReparsePoint, absolutePath, "file is a reparse point");
                return new LmuSaveEntry(name, category, absolutePath, hash, length, lastWrite, null,
                    issues.ToImmutableArray());
            }

            length = fileSystem.GetFileLength(file);
            lastWrite = ToUtc(fileSystem.GetLastWriteTimeUtc(file));
            if (length < 0)
            {
                Add(issues, LmuSaveIssueKind.IoError, absolutePath, "negative file length");
                return new LmuSaveEntry(name, category, absolutePath, hash, length, lastWrite, null,
                    issues.ToImmutableArray());
            }
            if (length > LmuSaveReader.MaxInputBytes)
            {
                Add(issues, LmuSaveIssueKind.FileTooLarge, absolutePath, $"{length} bytes");
                return new LmuSaveEntry(name, category, absolutePath, hash, length, lastWrite, null,
                    issues.ToImmutableArray());
            }

            byte[] bytes;
            try
            {
                bytes = fileSystem.ReadAllBytes(file, LmuSaveReader.MaxInputBytes);
            }
            catch (LmuSaveFileReadLimitException)
            {
                Add(issues, LmuSaveIssueKind.FileTooLarge, absolutePath,
                    "bounded read exceeded the input budget");
                return new LmuSaveEntry(name, category, absolutePath, hash, length, lastWrite, null,
                    issues.ToImmutableArray());
            }

            hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (bytes.LongLength != length)
                Add(issues, LmuSaveIssueKind.FileChangedDuringScan, absolutePath,
                    $"read {bytes.LongLength} bytes, metadata {length}");
            var afterLength = fileSystem.GetFileLength(file);
            var afterWrite = ToUtc(fileSystem.GetLastWriteTimeUtc(file));
            if (afterLength != length || afterWrite != lastWrite)
                Add(issues, LmuSaveIssueKind.FileChangedDuringScan, absolutePath, "metadata changed while reading");

            byte[]? second = null;
            try
            {
                second = fileSystem.ReadAllBytes(file, LmuSaveReader.MaxInputBytes);
            }
            catch (LmuSaveFileReadLimitException)
            {
                Add(issues, LmuSaveIssueKind.FileTooLarge, absolutePath,
                    "bounded re-read exceeded the input budget");
            }
            if (second is not null && !bytes.AsSpan().SequenceEqual(second))
                Add(issues, LmuSaveIssueKind.FileChangedDuringScan, absolutePath, "bytes changed while reading");

            var read = LmuSaveReader.Read(bytes);
            save = read.Save;
            issues.AddRange(read.Issues);
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            Add(issues, exception is UnauthorizedAccessException
                    ? LmuSaveIssueKind.AccessDenied
                    : LmuSaveIssueKind.IoError,
                absolutePath, exception.Message);
        }

        return new LmuSaveEntry(name, category, absolutePath, hash, length, lastWrite, save,
            issues.ToImmutableArray());
    }

    private static void VerifySetStable(
        string root,
        ImmutableArray<LmuSaveEntry>.Builder entries,
        ILmuSaveFileSystem fileSystem,
        List<LmuSaveIssue> issues)
    {
        var current = new List<(LmuSaveCategory Category, string Name, long Length, DateTimeOffset LastWrite)>();
        try
        {
            if (IsReparsePoint(fileSystem.GetAttributes(root)))
            {
                Add(issues, LmuSaveIssueKind.SetChangedDuringScan, root, "root became a reparse point");
                return;
            }
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            Add(issues, LmuSaveIssueKind.SetChangedDuringScan, root, exception.Message);
            return;
        }

        foreach (var (category, directory) in Categories())
        {
            var categoryPath = Path.Combine(root, directory);
            try
            {
                if (!fileSystem.DirectoryExists(categoryPath))
                {
                    Add(issues, LmuSaveIssueKind.SetChangedDuringScan, categoryPath, "category disappeared");
                    return;
                }
                if (IsReparsePoint(fileSystem.GetAttributes(categoryPath)))
                {
                    Add(issues, LmuSaveIssueKind.SetChangedDuringScan, categoryPath,
                        "category became a reparse point");
                    return;
                }
                if (fileSystem.GetDirectories(categoryPath).Length > 0)
                {
                    Add(issues, LmuSaveIssueKind.SetChangedDuringScan, categoryPath,
                        "subdirectory appeared during scan");
                    return;
                }

                foreach (var file in fileSystem.GetFiles(categoryPath))
                {
                    if (!string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (IsReparsePoint(fileSystem.GetAttributes(file)))
                    {
                        Add(issues, LmuSaveIssueKind.SetChangedDuringScan, file,
                            "file became a reparse point");
                        return;
                    }
                    current.Add((category, Path.GetFileName(file), fileSystem.GetFileLength(file),
                        ToUtc(fileSystem.GetLastWriteTimeUtc(file))));
                }
            }
            catch (Exception exception) when (IsIoException(exception))
            {
                Add(issues, LmuSaveIssueKind.SetChangedDuringScan, categoryPath, exception.Message);
                return;
            }
        }

        var before = entries
            .Select(entry => (entry.Category, entry.Name, entry.Length, entry.LastWriteTimeUtc))
            .OrderBy(item => item.Category)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var after = current
            .OrderBy(item => item.Category)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (before.Length != after.Length || !before.SequenceEqual(after))
            Add(issues, LmuSaveIssueKind.SetChangedDuringScan, root, "save set changed during scan");
    }

    private static LmuSaveScanResult Result(
        string root,
        DateTimeOffset scannedAt,
        DateTimeOffset completedAt,
        ImmutableArray<LmuSaveEntry>.Builder entries,
        List<LmuSaveIssue> globalIssues)
    {
        var immutableEntries = entries.ToImmutable();
        var status = globalIssues.Any(issue => issue.IsCorrupt)
                     || immutableEntries.Any(entry => entry.HasCorruptIssues)
            ? LmuSaveScanStatus.Corrupt
            : globalIssues.Any(issue => issue.IsIncomplete)
              || immutableEntries.Any(entry => entry.HasIncompleteIssues)
                ? LmuSaveScanStatus.Incomplete
                : immutableEntries.IsEmpty
                    ? LmuSaveScanStatus.CompleteEmpty
                    : LmuSaveScanStatus.Complete;

        return new LmuSaveScanResult(
            root,
            status,
            scannedAt,
            completedAt,
            immutableEntries,
            globalIssues.ToImmutableArray(),
            LmuSaveFingerprints.Set(immutableEntries));
    }

    private static IEnumerable<(LmuSaveCategory Category, string Directory)> Categories()
    {
        yield return (LmuSaveCategory.RaceWeekend, RaceWeekendDirectory);
        yield return (LmuSaveCategory.Backup, BackupDirectory);
    }

    private static bool IsReparsePoint(FileAttributes attributes) =>
        (attributes & FileAttributes.ReparsePoint) != 0;

    private static DateTimeOffset ToUtc(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        return new DateTimeOffset(utc);
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return path;
        }
    }

    private static bool IsPathException(Exception exception) =>
        exception is ArgumentException or NotSupportedException or PathTooLongException;

    private static bool IsIoException(Exception exception) =>
        exception is UnauthorizedAccessException or IOException or SecurityException
            or ArgumentException or NotSupportedException or PathTooLongException;

    private static void Add(List<LmuSaveIssue> issues, LmuSaveIssueKind kind, string path, string detail) =>
        issues.Add(new LmuSaveIssue(kind, path, detail));

    private sealed class CategoryNameComparer : IEqualityComparer<(LmuSaveCategory Category, string Name)>
    {
        public bool Equals((LmuSaveCategory Category, string Name) x, (LmuSaveCategory Category, string Name) y) =>
            x.Category == y.Category && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((LmuSaveCategory Category, string Name) obj) =>
            HashCode.Combine(obj.Category, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
