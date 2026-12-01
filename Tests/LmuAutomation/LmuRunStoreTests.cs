using System.IO;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

public sealed class LmuRunStoreTests : IDisposable
{
    private readonly string _dir;

    public LmuRunStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lmu-run-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private LmuRun Run(LmuRunStatus status = LmuRunStatus.Created)
    {
        var install = Path.Combine(_dir, "install");
        return new LmuRun
        {
            RunId = "run-1",
            Status = status,
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            NotBeforeUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Request = new LmuRunRequestSnapshot(
                "wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95, 1,
                [new LmuRunSessionRequest(SessionKind.Race, TimeSpan.FromMinutes(10))]),
            ExpectedTrackNames = ["8 Hours of Bahrain"],
            InstallDirectory = install,
            ResultsRoot = Path.Combine(install, "UserData", "Log", "Results"),
        };
    }

    [Fact]
    public async Task LoadReturnsNullWhenNoFile() =>
        Assert.Null(await new LmuRunStore(_dir).LoadAsync());

    [Fact]
    public async Task SaveAndLoadRoundTrips()
    {
        var store = new LmuRunStore(_dir);
        var run = Run(LmuRunStatus.AwaitingResult);

        await store.SaveAsync(run);
        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        Assert.Equal("run-1", loaded!.RunId);
        Assert.Equal(LmuRunStatus.AwaitingResult, loaded.Status);
        Assert.Equal(SessionKind.Race, loaded.Request.Sessions[0].Kind);
        Assert.Equal(["8 Hours of Bahrain"], loaded.ExpectedTrackNames);
    }

    [Fact]
    public async Task ClearRemovesTheRun()
    {
        var store = new LmuRunStore(_dir);
        await store.SaveAsync(Run());
        await store.ClearAsync();

        Assert.Null(await store.LoadAsync());
    }

    [Fact]
    public async Task LoadThrowsOnUnknownSchemaVersion()
    {
        var store = new LmuRunStore(_dir);
        await store.SaveAsync(Run());

        var path = Path.Combine(_dir, LmuRunStore.DefaultFileName);
        var json = File.ReadAllText(path).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 999");
        File.WriteAllText(path, json);

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.LoadAsync());
        Assert.Equal(LmuPersistenceError.UnknownSchemaVersion, ex.Error);
    }

    [Fact]
    public async Task LoadThrowsOnCorruptAndPreservesTheFile()
    {
        var path = Path.Combine(_dir, LmuRunStore.DefaultFileName);
        File.WriteAllText(path, "garbage {");

        await Assert.ThrowsAsync<LmuPersistenceException>(() => new LmuRunStore(_dir).LoadAsync());
        Assert.Equal("garbage {", File.ReadAllText(path));
    }

    [Fact]
    public async Task RejectsEmptyRunId()
    {
        var store = new LmuRunStore(_dir);
        var run = Run() with { RunId = " " };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsAnEmptyRequestedSessionList()
    {
        var store = new LmuRunStore(_dir);
        var run = Run() with
        {
            Request = new LmuRunRequestSnapshot(
                "wec2025", "track-1", "car-1", "LMGT3", ["GT3"], 20, 95, 1, []),
        };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsAnUnsetTimestamp()
    {
        var store = new LmuRunStore(_dir);
        var run = Run() with { CreatedAtUtc = default };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsANonUtcTimestamp()
    {
        var store = new LmuRunStore(_dir);
        var run = Run() with { NotBeforeUtc = DateTime.Now }; // Kind.Local

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsACollectedSessionWithoutCompleteEvidence()
    {
        var store = new LmuRunStore(_dir);
        var run = Run() with
        {
            Sessions =
            [
                new LmuRunSession
                {
                    Kind = SessionKind.Race,
                    Status = LmuRunSessionStatus.Collected,
                    Result = new LmuSessionResult(1, false, 0, []),
                    Evidence = null,
                },
            ],
        };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsAResumableRunWithoutFrozenRoots()
    {
        var store = new LmuRunStore(_dir);
        var run = Run(LmuRunStatus.AwaitingResult) with { InstallDirectory = null, ResultsRoot = null };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsARelativeResultsRoot()
    {
        var store = new LmuRunStore(_dir);
        var run = Run(LmuRunStatus.AwaitingResult) with { ResultsRoot = Path.Combine("UserData", "Log", "Results") };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsAnInconsistentResultsRoot()
    {
        var store = new LmuRunStore(_dir);
        var run = Run(LmuRunStatus.AwaitingResult) with { ResultsRoot = Path.Combine(_dir, "somewhere", "else") };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsADriveRelativeInstallDirectory()
    {
        var store = new LmuRunStore(_dir);
        // "C:LMU" is drive-relative: Path.IsPathRooted accepts it, but it is not identity.
        var run = Run(LmuRunStatus.AwaitingResult) with { InstallDirectory = "C:LMU" };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task RejectsARootRelativeResultsRoot()
    {
        var store = new LmuRunStore(_dir);
        // "\LMU" is root-relative: Path.IsPathRooted accepts it, but it is not fully qualified.
        var run = Run(LmuRunStatus.AwaitingResult) with { ResultsRoot = @"\LMU" };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(run));
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }
}
