using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.SaveRefresh;

public sealed class LmuSavePhysicalPipelineTests
{
    [Fact]
    public void PhysicalScanBaselineFreshSaveMatchesUnique()
    {
        var root = CreateRoot();
        try
        {
            var fileSystem = new PhysicalLmuSaveFileSystem();
            var baselineTime = new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
            var emptyScan = LmuSaveScanner.Scan(root, fileSystem, () => baselineTime);
            Assert.Equal(LmuSaveScanStatus.CompleteEmpty, emptyScan.Status);
            Assert.True(LmuSaveScanner.TryCreateBaseline(emptyScan, out var baseline, out _));
            Assert.NotNull(baseline);

            var attemptStart = baselineTime.AddMinutes(1);
            var savePath = Path.Combine(
                root, LmuSaveScanner.RaceWeekendDirectory, "fresh-physical.json");
            File.WriteAllBytes(savePath, LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
            File.SetLastWriteTimeUtc(savePath, attemptStart.AddMinutes(1).UtcDateTime);

            var scanTime = attemptStart.AddMinutes(5);
            var freshScan = LmuSaveScanner.Scan(root, fileSystem, () => scanTime);
            Assert.Equal(LmuSaveScanStatus.Complete, freshScan.Status);
            Assert.Single(freshScan.Entries);

            var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
                freshScan, baseline, attemptStart: attemptStart));

            Assert.Equal(LmuSaveMatchOutcome.UniqueMatch, result.Outcome);
            Assert.NotNull(result.Matched);
            Assert.Equal(savePath, result.Matched!.AbsolutePath);
            Assert.True(result.CanSaveProgress);
            Assert.False(result.CanConfirmFinalDnf);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void PhysicalEt0BadZlibWithConsistentLengthsIsCorruptAndBlocksActions()
    {
        var root = CreateRoot();
        try
        {
            var fileSystem = new PhysicalLmuSaveFileSystem();
            var baselineTime = new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
            var emptyScan = LmuSaveScanner.Scan(root, fileSystem, () => baselineTime);
            Assert.True(LmuSaveScanner.TryCreateBaseline(emptyScan, out var baseline, out _));
            Assert.NotNull(baseline);

            var inner = LmuSaveTestData.InnerJson(sessionET: 0);
            var compressed = LmuSaveTestData.Compress(inner);
            var truncated = compressed[..^1];
            var badSave = LmuSaveTestData.Envelope(inner,
                uncompressedSize: Encoding.UTF8.GetByteCount(inner),
                encodedSize: truncated.LongLength,
                compressedDataOverride: Convert.ToBase64String(truncated));

            var attemptStart = baselineTime.AddMinutes(1);
            var savePath = Path.Combine(
                root, LmuSaveScanner.RaceWeekendDirectory, "bad-et0.json");
            File.WriteAllBytes(savePath, badSave);
            File.SetLastWriteTimeUtc(savePath, attemptStart.AddMinutes(1).UtcDateTime);

            var scanTime = attemptStart.AddMinutes(5);
            var scan = LmuSaveScanner.Scan(root, fileSystem, () => scanTime);
            Assert.Equal(LmuSaveScanStatus.Corrupt, scan.Status);
            var entry = Assert.Single(scan.Entries);
            Assert.Contains(entry.Issues, issue => issue.Kind == LmuSaveIssueKind.ZlibInvalid);

            var result = LmuSaveMatcher.Match(LmuSaveTestData.Input(
                scan, baseline, attemptStart: attemptStart));

            Assert.NotEqual(LmuSaveMatchOutcome.UniqueMatch, result.Outcome);
            Assert.NotEqual(LmuSaveMatchOutcome.NoMatch, result.Outcome);
            Assert.False(result.CanSaveProgress);
            Assert.False(result.CanConfirmFinalDnf);
        }
        finally
        {
            Delete(root);
        }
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
