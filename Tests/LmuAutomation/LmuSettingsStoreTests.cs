using System.IO;
using System.Text;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

public sealed class LmuSettingsStoreTests : IDisposable
{
    private readonly string _dir;

    public LmuSettingsStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lmu-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private LmuSettingsStore NewStore() => new(_dir);

    [Fact]
    public async Task LoadReturnsSafeDefaultsWhenNoFile()
    {
        var store = NewStore();
        var s = await store.LoadAsync();

        Assert.Equal(1, s.SchemaVersion);
        Assert.Null(s.InstallDirectory);
        Assert.Null(s.Season);
        Assert.Equal(95, s.AiDifficulty);
        Assert.Equal(TimeSpan.FromMinutes(30), s.PracticeLength);
        Assert.Equal(TimeSpan.FromMinutes(15), s.QualifyingLength);
        Assert.Equal(TimeSpan.FromMinutes(30), s.RaceLength);
        Assert.False(s.AutoLaunch); // dangerous default: no auto-launch on app start
    }

    [Fact]
    public async Task SaveAndLoadRoundTrips()
    {
        var store = NewStore();
        var saved = LmuSettings.Default(1) with
        {
            InstallDirectory = @"C:\Steam\steamapps\common\Le Mans Ultimate",
            Season = "elms2025",
            CarClass = "LMGT3",
            GridFilterNames = ["GT3"],
            ParticipantCount = 20,
            AiDifficulty = 88,
            RaceLength = TimeSpan.FromMinutes(45),
        };

        await store.SaveAsync(saved);
        var loaded = await store.LoadAsync();

        Assert.Equal(@"C:\Steam\steamapps\common\Le Mans Ultimate", loaded.InstallDirectory);
        Assert.Equal("elms2025", loaded.Season);
        Assert.Equal("LMGT3", loaded.CarClass);
        Assert.Equal(["GT3"], loaded.GridFilterNames);
        Assert.Equal(20, loaded.ParticipantCount);
        Assert.Equal(88, loaded.AiDifficulty);
        Assert.Equal(TimeSpan.FromMinutes(45), loaded.RaceLength);
    }

    [Theory]
    [InlineData(74)]
    [InlineData(101)]
    [InlineData(double.NaN)]
    public async Task RejectsOutOfRangeAi(double ai)
    {
        var store = NewStore();
        var settings = LmuSettings.Default(1) with { AiDifficulty = ai };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(settings));
        Assert.Equal(LmuPersistenceError.InvalidInput, ex.Error);
    }

    [Fact]
    public async Task RejectsUnknownSeason()
    {
        var store = NewStore();
        var settings = LmuSettings.Default(1) with { Season = "not-a-season" };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(settings));
        Assert.Equal(LmuPersistenceError.InvalidInput, ex.Error);
    }

    [Fact]
    public async Task RejectsUnknownCarClass()
    {
        var store = NewStore();
        var settings = LmuSettings.Default(1) with { CarClass = "Nope" };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.SaveAsync(settings));
        Assert.Equal(LmuPersistenceError.InvalidInput, ex.Error);
    }

    [Fact]
    public async Task LoadThrowsOnUnknownSchemaVersion()
    {
        File.WriteAllText(Path.Combine(_dir, LmuSettingsStore.DefaultFileName),
            """{"schemaVersion":999,"aiDifficulty":95}""");

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => NewStore().LoadAsync());
        Assert.Equal(LmuPersistenceError.UnknownSchemaVersion, ex.Error);
    }

    [Fact]
    public async Task LoadThrowsOnCorruptJsonAndPreservesTheFile()
    {
        var path = Path.Combine(_dir, LmuSettingsStore.DefaultFileName);
        File.WriteAllText(path, "not json {");

        await Assert.ThrowsAsync<LmuPersistenceException>(() => NewStore().LoadAsync());
        Assert.Equal("not json {", File.ReadAllText(path)); // untouched
    }

    [Fact]
    public async Task LoadThrowsOnUnknownField()
    {
        File.WriteAllText(Path.Combine(_dir, LmuSettingsStore.DefaultFileName),
            """{"schemaVersion":1,"aiDifficulty":95,"bogusField":true}""");

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => NewStore().LoadAsync());
        Assert.Equal(LmuPersistenceError.CorruptFile, ex.Error);
    }
}
