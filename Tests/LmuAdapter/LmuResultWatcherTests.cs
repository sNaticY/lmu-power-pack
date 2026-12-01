using System.Diagnostics;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuResultWatcherTests : IDisposable
{
    private readonly string _tempRoot;

    public LmuResultWatcherTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lmu-watcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static readonly string FixturePath =
        Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml");

    private string CopyFixture(string fileName = "race-multiclass.xml") =>
        CopyFixtureTo(FixturePath, fileName);

    private string CopyFixtureTo(string source, string fileName)
    {
        var target = Path.Combine(_tempRoot, fileName);
        File.Copy(source, target);
        return target;
    }

    private static LmuResultCriteria Criteria(DateTime? notBefore = null) =>
        new(SessionKind.Race, ["8 Hours of Bahrain"], "63_25_IRON3E8BB8AD", notBefore ?? DateTime.MinValue);

    [Fact]
    public async Task StopsAnEndedSessionWithoutWaitingForeverButKeepsExistingResults()
    {
        var watcher = new LmuResultWatcher(_tempRoot);
        var stopped = await Assert.ThrowsAsync<LmuAutomationException>(() => watcher.WaitForResultAsync(
            Criteria(), CancellationToken.None, _ => Task.FromResult<string?>("Session ended.")));
        Assert.Equal("Session ended.", stopped.Message);
        var written = CopyFixture();
        var match = await watcher.WaitForResultAsync(Criteria(), CancellationToken.None,
            _ => throw new InvalidOperationException("An existing result must be checked first."));
        Assert.Equal(written, match.FilePath);
    }

    [Fact]
    public async Task FindsAMatchingResultFile()
    {
        var written = CopyFixture();
        var watcher = new LmuResultWatcher(_tempRoot);

        var match = await watcher.WaitForResultAsync(Criteria(), CancellationToken.None);

        Assert.Equal(written, match.FilePath);
        Assert.Equal(SessionKind.Race, match.Document.SessionKind);
        Assert.Equal("1.4000", match.Document.GameVersion);
        Assert.NotEmpty(match.RawContent);
    }

    [Fact]
    public async Task ReturnsTheExactBytesItParsed()
    {
        var written = CopyFixture();
        var watcher = new LmuResultWatcher(_tempRoot);

        var match = await watcher.WaitForResultAsync(Criteria(), CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(written), match.RawContent);
        Assert.Equal(new FileInfo(written).Length, match.RawContent.LongLength);
    }

    [Fact]
    public async Task CancelsPromptlyWhileWaiting()
    {
        // The results directory exists but holds no matching file, so the watcher blocks in its
        // wait loop. Cancelling must return promptly — the settle retry (Task.Delay) and the 5 s
        // poll (SemaphoreSlim.WaitAsync) both honour the token rather than sleeping through it.
        var watcher = new LmuResultWatcher(_tempRoot);
        using var cts = new CancellationTokenSource();

        var pending = watcher.WaitForResultAsync(Criteria(DateTime.UtcNow), cts.Token);

        await Task.Delay(150);
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2),
            $"cancellation should return promptly, took {sw.Elapsed}");
    }

    [Fact]
    public async Task RejectsAResultFileWrittenBeforeTheWeekendStarted()
    {
        var written = CopyFixture();
        File.SetLastWriteTime(written, new DateTime(2020, 1, 1));

        // NotBefore after the file's write time: the watcher must keep waiting, so we cancel to
        // confirm it never settled on the stale file.
        var watcher = new LmuResultWatcher(_tempRoot);
        using var cts = new CancellationTokenSource();

        var pending = watcher.WaitForResultAsync(Criteria(new DateTime(2025, 1, 22)), cts.Token);

        await Task.Delay(150);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task ThrowsWhenTheResultsDirectoryDoesNotExist()
    {
        var watcher = new LmuResultWatcher(Path.Combine(_tempRoot, "does", "not", "exist"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            watcher.WaitForResultAsync(Criteria(), CancellationToken.None));
    }

    [Fact]
    public async Task ParsesAUtf8BomDocument()
    {
        // A UTF-8 BOM (EF BB BF) document must parse: the decode is BOM-aware, not a forced UTF-8
        // byte-to-string conversion, which leaves a leading U+FEFF that XDocument rejects.
        var fixtureBytes = File.ReadAllBytes(FixturePath);
        var withBom = new byte[3 + fixtureBytes.Length];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        Array.Copy(fixtureBytes, 0, withBom, 3, fixtureBytes.Length);

        var target = Path.Combine(_tempRoot, "bom-race.xml");
        File.WriteAllBytes(target, withBom);

        var watcher = new LmuResultWatcher(_tempRoot);
        var match = await watcher.WaitForResultAsync(Criteria(), CancellationToken.None);

        Assert.Equal(SessionKind.Race, match.Document.SessionKind);
        // RawContent retains the exact on-disk bytes (including the BOM) for provenance hashing.
        Assert.Equal(withBom, match.RawContent);
    }

    [Fact]
    public async Task ReadsAFileStillHeldOpenByAWriter()
    {
        // The game writes results incrementally and may keep the file open; the watcher must open
        // with FileShare.ReadWrite | FileShare.Delete so it can read while a writer holds it.
        var written = CopyFixture("shared-race.xml");

        await using var writer = new FileStream(written, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var watcher = new LmuResultWatcher(_tempRoot);

        var match = await watcher.WaitForResultAsync(Criteria(), CancellationToken.None);

        Assert.Equal(SessionKind.Race, match.Document.SessionKind);
        Assert.Equal(written, match.FilePath);
    }
}
