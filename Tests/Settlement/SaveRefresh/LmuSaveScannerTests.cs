using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LMUPowerPack.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.SaveRefresh;

public sealed class LmuSaveScannerTests
{
    [Fact]
    public void EmptyAccessibleCategoriesAreCompleteEmpty()
    {
        var root = CreateRoot();
        try
        {
            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.CompleteEmpty, scan.Status);
            Assert.True(scan.IsComplete);
            Assert.True(scan.IsEmpty);
            Assert.Empty(scan.Issues);
            Assert.Equal(TimeSpan.Zero, scan.ScannedAtUtc.Offset);
            Assert.False(string.IsNullOrWhiteSpace(scan.SetDigest));
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void MissingRootIsIncompleteNotEmpty()
    {
        var root = LmuSaveTestData.TempRoot();

        var scan = LmuSaveScanner.Scan(root);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.MissingRoot);
        Assert.True(scan.IsEmpty);
        Assert.NotEqual(LmuSaveScanStatus.CompleteEmpty, scan.Status);
    }

    [Fact]
    public void MissingCategoryIsIncomplete()
    {
        var root = CreateRoot();
        try
        {
            Directory.Delete(Path.Combine(root, LmuSaveScanner.BackupDirectory));
            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
            Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.MissingCategory);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void CategoryPathThatIsAFileIsIncomplete()
    {
        var root = CreateRoot();
        try
        {
            var racePath = Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory);
            Directory.Delete(racePath);
            File.WriteAllText(racePath, "not a directory");

            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
            Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.CategoryNotDirectory);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void ValidScanCollectsMetadataObservationAndSetDigest()
    {
        var root = CreateRoot();
        try
        {
            var raceBytes = LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson());
            var backupBytes = LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson(sessionET: 0));
            var racePath = Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory, "2426641870-a.json");
            var backupPath = Path.Combine(root, LmuSaveScanner.BackupDirectory, "2300278271.json");
            File.WriteAllBytes(racePath, raceBytes);
            File.WriteAllBytes(backupPath, backupBytes);

            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Complete, scan.Status);
            Assert.Equal(2, scan.Entries.Length);
            Assert.Empty(scan.Issues);
            Assert.Equal(TimeSpan.Zero, scan.CompletedAtUtc.Offset);
            Assert.True(scan.CompletedAtUtc >= scan.ScannedAtUtc);
            var race = scan.Entries.Single(entry => entry.Category == LmuSaveCategory.RaceWeekend);
            Assert.Equal("2426641870-a.json", race.Name);
            Assert.Equal(Path.GetFullPath(racePath), race.AbsolutePath);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(raceBytes)), race.Sha256);
            Assert.Equal(raceBytes.LongLength, race.Length);
            Assert.Equal(TimeSpan.Zero, race.LastWriteTimeUtc.Offset);
            Assert.NotNull(race.Save);
            Assert.True(race.IsMidSession);
            Assert.Empty(race.Issues);

            var backup = scan.Entries.Single(entry => entry.Category == LmuSaveCategory.Backup);
            Assert.Equal("2300278271.json", backup.Name);
            Assert.False(backup.IsMidSession);
            Assert.False(string.IsNullOrWhiteSpace(scan.SetDigest));
            Assert.True(LmuSaveScanner.TryCreateBaseline(scan, out var baseline, out var baselineIssues));
            Assert.Empty(baselineIssues);
            Assert.NotNull(baseline);
            Assert.Equal(2, baseline.Entries.Length);
            Assert.Equal(scan.SetDigest, baseline.SetDigest);
            Assert.Equal(scan.CompletedAtUtc, baseline.CapturedAtUtc);
            Assert.Equal(TimeSpan.Zero, baseline.CapturedAtUtc.Offset);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void CorruptEntryMakesScanCorrupt()
    {
        var root = CreateRoot();
        try
        {
            File.WriteAllBytes(
                Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory, "bad.json"),
                [1, 2, 3, 4]);

            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Corrupt, scan.Status);
            var entry = Assert.Single(scan.Entries);
            Assert.Null(entry.Save);
            Assert.True(entry.HasCorruptIssues);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void RootLevelUnrelatedContentIsIgnoredNotTraversed()
    {
        var fake = CreateFake();
        fake.AddFile(Path.Combine(fake.Root, "unrelated.json"),
            LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.CompleteEmpty, scan.Status);
        Assert.Empty(scan.Entries);
    }

    [Fact]
    public void PhysicalBoundedReadStopsAtBudget()
    {
        var root = LmuSaveTestData.TempRoot();
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "small.bin");
        File.WriteAllBytes(path, new byte[1024]);
        try
        {
            var fileSystem = new PhysicalLmuSaveFileSystem();
            Assert.Throws<LmuSaveFileReadLimitException>(
                () => fileSystem.ReadAllBytes(path, 100));
            Assert.Equal(1024, fileSystem.ReadAllBytes(path, 1024).Length);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void BoundedReadLimitIsFileTooLarge()
    {
        var fake = CreateFake();
        var path = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        fake.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.ReadError = _ => new LmuSaveFileReadLimitException(path, LmuSaveReader.MaxInputBytes);

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        var entry = Assert.Single(scan.Entries);
        Assert.Null(entry.Save);
        Assert.Contains(entry.Issues, issue => issue.Kind == LmuSaveIssueKind.FileTooLarge);
    }

    [Fact]
    public void EscapedLoneSurrogateMakesScanCorruptWithoutThrowing()
    {
        var root = CreateRoot();
        try
        {
            var inner = "{\"saveVersion\":18,\"bad\\uD800Name\":1}";
            File.WriteAllBytes(
                Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory, "bad-unicode.json"),
                LmuSaveTestData.Envelope(inner));

            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Corrupt, scan.Status);
            var entry = Assert.Single(scan.Entries);
            Assert.Contains(entry.Issues, issue => issue.Kind == LmuSaveIssueKind.JsonInvalid);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void MalformedKnownOptionalFieldMakesScanIncomplete()
    {
        var root = CreateRoot();
        try
        {
            var node = JsonNode.Parse(LmuSaveTestData.InnerJson())!;
            node["SessionPreset"]!["Grid"] = JsonValue.Create("not-an-array");
            File.WriteAllBytes(
                Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory, "bad-grid.json"),
                LmuSaveTestData.Envelope(node.ToJsonString()));

            var scan = LmuSaveScanner.Scan(root);

            Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
            var entry = Assert.Single(scan.Entries);
            Assert.Contains(entry.Issues, issue => issue.Kind == LmuSaveIssueKind.InvalidField);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void SubdirectoryAppearingDuringScanIsIncomplete()
    {
        var fake = CreateFake();
        var racePath = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory);
        fake.AddFile(Path.Combine(racePath, "save.json"),
            LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.OnGetFilesCompleted = (enumeratedPath, count) =>
        {
            if (count == 1 && string.Equals(enumeratedPath, racePath, StringComparison.OrdinalIgnoreCase))
                fake.AddDirectory(Path.Combine(racePath, "late-directory"));
        };

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.SetChangedDuringScan);
    }

    [Fact]
    public void ReparsePointAppearingDuringScanIsIncomplete()
    {
        var fake = CreateFake();
        var path = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        fake.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.OnReadCompleted = (readPath, count) =>
        {
            if (count == 1 && string.Equals(readPath, path, StringComparison.OrdinalIgnoreCase))
                fake.ReparseFiles.Add(path);
        };

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.SetChangedDuringScan);
    }

    [Fact]
    public void ConcurrentByteChangeIsIncomplete()
    {
        var fake = CreateFake();
        var path = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        fake.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.OnReadCompleted = (readPath, count) =>
        {
            if (count == 1 && string.Equals(readPath, path, StringComparison.OrdinalIgnoreCase))
                fake.Files[path].Bytes = LmuSaveTestData.Envelope(
                    LmuSaveTestData.InnerJson(sessionET: 300));
        };

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Entries[0].Issues,
            issue => issue.Kind == LmuSaveIssueKind.FileChangedDuringScan);
    }

    [Fact]
    public void ConcurrentMetadataChangeIsIncomplete()
    {
        var fake = CreateFake();
        var path = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        fake.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.OnReadCompleted = (readPath, count) =>
        {
            if (count == 1 && string.Equals(readPath, path, StringComparison.OrdinalIgnoreCase))
                fake.Files[path].LastWrite = LmuSaveTestData.DefaultScanTime.AddMinutes(-1);
        };

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Entries[0].Issues,
            issue => issue.Kind == LmuSaveIssueKind.FileChangedDuringScan);
    }

    [Fact]
    public void ConcurrentSetChangeIsIncomplete()
    {
        var fake = CreateFake();
        var racePath = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory);
        var path = Path.Combine(racePath, "save.json");
        fake.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fake.OnGetFilesCompleted = (enumeratedPath, count) =>
        {
            if (count == 1 && string.Equals(enumeratedPath, racePath, StringComparison.OrdinalIgnoreCase))
                fake.AddFile(Path.Combine(racePath, "new.json"),
                    LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        };

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Issues, issue => issue.Kind == LmuSaveIssueKind.SetChangedDuringScan);
    }

    [Fact]
    public void ReparseRootCategoryAndFileAreIncomplete()
    {
        var rootReparse = CreateFake();
        rootReparse.ReparseDirectories.Add(rootReparse.Root);
        Assert.Contains(
            LmuSaveScanner.Scan(rootReparse.Root, rootReparse, () => LmuSaveTestData.DefaultScanTime).Issues,
            issue => issue.Kind == LmuSaveIssueKind.ReparsePoint);

        var categoryReparse = CreateFake();
        categoryReparse.ReparseDirectories.Add(
            Path.Combine(categoryReparse.Root, LmuSaveScanner.RaceWeekendDirectory));
        Assert.Contains(
            LmuSaveScanner.Scan(categoryReparse.Root, categoryReparse, () => LmuSaveTestData.DefaultScanTime).Issues,
            issue => issue.Kind == LmuSaveIssueKind.ReparsePoint);

        var fileReparse = CreateFake();
        var filePath = Path.Combine(fileReparse.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        fileReparse.AddFile(filePath, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        fileReparse.ReparseFiles.Add(filePath);
        var scan = LmuSaveScanner.Scan(fileReparse.Root, fileReparse, () => LmuSaveTestData.DefaultScanTime);
        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Entries[0].Issues, issue => issue.Kind == LmuSaveIssueKind.ReparsePoint);
    }

    [Fact]
    public void AccessAndReadErrorsAreIncompleteNotEmpty()
    {
        var accessDenied = CreateFake();
        accessDenied.GetFilesError = _ => new UnauthorizedAccessException("denied");
        var denied = LmuSaveScanner.Scan(accessDenied.Root, accessDenied, () => LmuSaveTestData.DefaultScanTime);
        Assert.Equal(LmuSaveScanStatus.Incomplete, denied.Status);
        Assert.Contains(denied.Issues, issue => issue.Kind == LmuSaveIssueKind.AccessDenied);

        var readError = CreateFake();
        var path = Path.Combine(readError.Root, LmuSaveScanner.RaceWeekendDirectory, "save.json");
        readError.AddFile(path, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
        readError.ReadError = _ => new IOException("read failed");
        var failed = LmuSaveScanner.Scan(readError.Root, readError, () => LmuSaveTestData.DefaultScanTime);
        Assert.Equal(LmuSaveScanStatus.Incomplete, failed.Status);
        Assert.Contains(failed.Entries[0].Issues, issue => issue.Kind == LmuSaveIssueKind.IoError);
    }

    [Fact]
    public void UnexpectedSubdirectoryIsNotTraversed()
    {
        var fake = CreateFake();
        var racePath = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory);
        var nested = Path.Combine(racePath, "nested");
        fake.AddDirectory(nested);
        fake.AddFile(Path.Combine(nested, "ignored.json"),
            LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Issues,
            issue => issue.Kind == LmuSaveIssueKind.UnexpectedDirectoryEntry);
        Assert.Empty(scan.Entries);
        Assert.DoesNotContain(scan.Entries, entry => entry.Name == "ignored.json");
    }

    [Fact]
    public void OversizedFileIsIncomplete()
    {
        var fake = CreateFake();
        var path = Path.Combine(fake.Root, LmuSaveScanner.RaceWeekendDirectory, "large.json");
        fake.AddFile(path, [1, 2, 3]);
        fake.Files[path].LengthOverride = LmuSaveReader.MaxInputBytes + 1;

        var scan = LmuSaveScanner.Scan(fake.Root, fake, () => LmuSaveTestData.DefaultScanTime);

        Assert.Equal(LmuSaveScanStatus.Incomplete, scan.Status);
        Assert.Contains(scan.Entries[0].Issues, issue => issue.Kind == LmuSaveIssueKind.FileTooLarge);
    }

    [Fact]
    public void BaselineRequiresCompleteUtcTimestamp()
    {
        var entry = LmuSaveTestData.Entry("save.json", LmuSaveTestData.Observation());
        var complete = LmuSaveTestData.Scan([entry]);

        Assert.True(LmuSaveScanner.TryCreateBaseline(complete, out var baseline, out var issues));
        Assert.Empty(issues);
        Assert.NotNull(baseline);
        Assert.True(baseline.IsComplete);
        Assert.Equal(TimeSpan.Zero, baseline.CapturedAtUtc.Offset);
        Assert.Single(baseline.Entries);

        Assert.True(LmuSaveScanner.TryCreateBaseline(
            LmuSaveTestData.Scan([]), out var emptyBaseline, out _));
        Assert.NotNull(emptyBaseline);
        Assert.True(emptyBaseline.IsComplete);

        Assert.False(LmuSaveScanner.TryCreateBaseline(
            LmuSaveTestData.Scan([entry], LmuSaveScanStatus.Incomplete),
            out _, out var incompleteIssues));
        Assert.Contains(incompleteIssues,
            issue => issue.Kind == LmuSaveIssueKind.IncompleteBaseline);

        Assert.False(LmuSaveScanner.TryCreateBaseline(
            LmuSaveTestData.Scan([entry], LmuSaveScanStatus.Corrupt),
            out _, out _));
        Assert.False(LmuSaveScanner.TryCreateBaseline(
            LmuSaveTestData.Scan([entry], scannedAt: DateTimeOffset.MinValue),
            out _, out _));
    }

    [Fact]
    public void RecheckFingerprintUsesSetDigest()
    {
        var saved = LmuSaveTestData.Scan([LmuSaveTestData.Entry("a.json", LmuSaveTestData.Observation())]);
        var same = LmuSaveTestData.Scan(
            [LmuSaveTestData.Entry("a.json", LmuSaveTestData.Observation())],
            scannedAt: LmuSaveTestData.DefaultScanTime.AddHours(1));
        var changed = LmuSaveTestData.Scan(
            [LmuSaveTestData.Entry("a.json", LmuSaveTestData.Observation(), sha: "OTHER")]);

        Assert.True(LmuSaveScanner.IsSameSet(saved, same));
        Assert.False(LmuSaveScanner.IsSameSet(saved, changed));
    }

    private static FakeSaveFileSystem CreateFake()
    {
        var root = LmuSaveTestData.TempRoot();
        var fake = new FakeSaveFileSystem(root);
        fake.AddDirectory(Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory));
        fake.AddDirectory(Path.Combine(root, LmuSaveScanner.BackupDirectory));
        return fake;
    }

    private static string CreateRoot()
    {
        var root = LmuSaveTestData.TempRoot();
        Directory.CreateDirectory(Path.Combine(root, LmuSaveScanner.RaceWeekendDirectory));
        Directory.CreateDirectory(Path.Combine(root, LmuSaveScanner.BackupDirectory));
        return root;
    }

    private static void Delete(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }
}
