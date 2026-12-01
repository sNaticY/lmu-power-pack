#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Persistence.Tests;

public class PersistenceTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "LMUPowerPack.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static void WriteSnapshot(string dir, string json) =>
        File.WriteAllText(Path.Combine(dir, DraftCareerStore.DefaultFileName), json);

    private static string Slot(
        string id,
        string name = "A",
        int ai = 80,
        string grade = "R",
        string score = "2.5",
        string source = "Manual",
        string extra = "") =>
        $"{{\"careerId\":\"{id}\",\"name\":\"{name}\",\"initialAiStrength\":{ai}," +
        $"\"licenseGrade\":\"{grade}\",\"licenseScore\":{score},\"source\":\"{source}\"{extra}}}";

    // ---- create / reload / selection ----

    [Fact]
    public async Task Create_then_reload_persists_slot_and_selection()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var created = await store.CreateAsync("  Rookie  ", 80);

            Assert.Equal("Rookie", created.Name); // trimmed
            Assert.Equal(80, created.InitialAiStrength);
            Assert.Equal(LicenseGrade.R, created.LicenseGrade);
            Assert.Equal(2.5m, created.LicenseScore);
            Assert.Equal(AiStrengthSource.Manual, created.Source);
            Assert.True(File.Exists(store.FilePath));

            var reloaded = await new DraftCareerStore(dir).LoadAsync();
            Assert.Equal(DraftCareerStore.CurrentSchemaVersion, reloaded.SchemaVersion);
            var slot = Assert.Single(reloaded.Slots!);
            Assert.Equal(created.CareerId, slot.CareerId);
            Assert.Equal("Rookie", slot.Name);
            Assert.Equal(created.CareerId.Value, reloaded.SelectedId);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Create_selects_newest_and_select_updates_selection()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var a = await store.CreateAsync("A", 75);
            var b = await store.CreateAsync("B", 97);

            var ws = await store.LoadAsync();
            Assert.Equal(2, ws.Slots!.Count);
            Assert.Equal(b.CareerId.Value, ws.SelectedId); // newest is selected by Create

            var selected = await store.SelectAsync(a.CareerId);
            Assert.Equal(a.CareerId, selected.CareerId);

            ws = await store.LoadAsync();
            Assert.Equal(a.CareerId.Value, ws.SelectedId);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Rename_updates_name_and_persists()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var a = await store.CreateAsync("A", 80);

            var renamed = await store.RenameAsync(a.CareerId, "  Ace  ");
            Assert.Equal("Ace", renamed.Name);

            var ws = await store.LoadAsync();
            Assert.Equal("Ace", Assert.Single(ws.Slots!).Name);
        }
        finally { DeleteDir(dir); }
    }

    // ---- invalid input does not mutate the file ----

    [Theory]
    [InlineData("", 80)]
    [InlineData("   ", 80)]
    [InlineData("A", 74)]
    [InlineData("A", 101)]
    public async Task Invalid_create_input_rejected_without_writing(string name, int ai)
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.CreateAsync(name, ai));
            Assert.Equal(DraftPersistenceError.InvalidInput, ex.Error);
            Assert.False(File.Exists(store.FilePath));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Oversized_name_rejected_without_writing()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var longName = new string('x', DraftCareerStore.NameMaxLength + 1);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.CreateAsync(longName, 80));
            Assert.Equal(DraftPersistenceError.InvalidInput, ex.Error);
            Assert.False(File.Exists(store.FilePath));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Select_unknown_career_throws_and_does_not_mutate()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            await store.CreateAsync("A", 80);
            var before = File.ReadAllText(store.FilePath);

            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(
                () => store.SelectAsync(new CareerId("does-not-exist")));
            Assert.Equal(DraftPersistenceError.InvalidInput, ex.Error);

            Assert.Equal(before, File.ReadAllText(store.FilePath));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Rename_unknown_career_throws_and_does_not_mutate()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            await store.CreateAsync("A", 80);
            var before = File.ReadAllText(store.FilePath);

            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(
                () => store.RenameAsync(new CareerId("nope"), "B"));
            Assert.Equal(DraftPersistenceError.InvalidInput, ex.Error);

            Assert.Equal(before, File.ReadAllText(store.FilePath));
        }
        finally { DeleteDir(dir); }
    }

    // ---- interrupted write preserves the previous snapshot ----

    private sealed class FailingStore : DraftCareerStore
    {
        private readonly Func<bool> _shouldFail;
        public FailingStore(string dir, Func<bool> shouldFail) : base(dir) => _shouldFail = shouldFail;

        protected override void CommitSnapshot(string tempPath, bool targetExists)
        {
            if (_shouldFail())
                throw new IOException("injected commit failure");
            base.CommitSnapshot(tempPath, targetExists);
        }
    }

    [Fact]
    public async Task Interrupted_write_preserves_previous_snapshot()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            await store.CreateAsync("A", 80);
            var before = File.ReadAllText(store.FilePath);

            var failing = new FailingStore(dir, () => true);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => failing.CreateAsync("B", 90));
            Assert.Equal(DraftPersistenceError.WriteFailed, ex.Error);

            // Original file unchanged and still readable.
            Assert.Equal(before, File.ReadAllText(store.FilePath));
            var reloaded = await new DraftCareerStore(dir).LoadAsync();
            var slot = Assert.Single(reloaded.Slots!);
            Assert.Equal("A", slot.Name);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Subsequent_write_keeps_backup_of_previous_snapshot()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            await store.CreateAsync("A", 80);
            var firstContent = File.ReadAllText(store.FilePath);

            await store.CreateAsync("B", 90);

            var backupPath = store.FilePath + ".bak";
            Assert.True(File.Exists(backupPath));
            Assert.Equal(firstContent, File.ReadAllText(backupPath));
            Assert.Equal(2, (await store.LoadAsync()).Slots!.Count);
        }
        finally { DeleteDir(dir); }
    }

    // ---- corrupt / unknown schema fails safely ----

    [Fact]
    public async Task Unknown_schema_version_fails_without_overwriting()
    {
        var dir = NewTempDir();
        try
        {
            const string json = "{\"schemaVersion\": 999, \"slots\": [], \"selectedId\": null}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.UnknownSchemaVersion, ex.Error);
            Assert.Equal(json, File.ReadAllText(store.FilePath)); // untouched
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Malformed_json_fails_safely()
    {
        var dir = NewTempDir();
        try
        {
            WriteSnapshot(dir, "{ this is not json");

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Duplicate_career_ids_are_rejected()
    {
        var dir = NewTempDir();
        try
        {
            var json = $"{{\"schemaVersion\":1,\"slots\":[{Slot("abc")},{Slot("abc", name: "B")}],\"selectedId\":\"abc\"}}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Dangling_selection_is_rejected()
    {
        var dir = NewTempDir();
        try
        {
            var json = $"{{\"schemaVersion\":1,\"slots\":[{Slot("abc")}],\"selectedId\":\"nope\"}}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    // ---- no official result/claim fields ----

    [Fact]
    public async Task Official_result_or_claim_fields_are_rejected()
    {
        var dir = NewTempDir();
        try
        {
            var json = $"{{\"schemaVersion\":1,\"slots\":[{Slot("abc", extra: ",\"results\":[{{\"eventId\":\"ev\"}}],\"claims\":[]")}],\"selectedId\":\"abc\"}}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Non_R_license_grade_is_rejected()
    {
        var dir = NewTempDir();
        try
        {
            var json = $"{{\"schemaVersion\":1,\"slots\":[{Slot("abc", grade: "D")}],\"selectedId\":\"abc\"}}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Non_initial_license_score_is_rejected()
    {
        var dir = NewTempDir();
        try
        {
            var json = $"{{\"schemaVersion\":1,\"slots\":[{Slot("abc", score: "3.0")}],\"selectedId\":\"abc\"}}";
            WriteSnapshot(dir, json);

            var store = new DraftCareerStore(dir);
            var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.LoadAsync());
            Assert.Equal(DraftPersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    // ---- concurrency: single writer ----

    [Fact]
    public async Task Concurrent_creates_are_serialized_without_corruption()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir);
            var tasks = Enumerable.Range(0, 8)
                .Select(i => store.CreateAsync($"C{i}", 75 + (i % 3)))
                .ToArray();
            await Task.WhenAll(tasks);

            var ws = await store.LoadAsync();
            Assert.Equal(8, ws.Slots!.Count);
            Assert.Equal(8, ws.Slots.Select(s => s.CareerId.Value).Distinct().Count());
            Assert.NotNull(ws.SelectedId);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task External_writer_lock_blocks_and_times_out()
    {
        var dir = NewTempDir();
        try
        {
            var store = new DraftCareerStore(dir, lockTimeout: TimeSpan.FromMilliseconds(150));
            var lockPath = store.FilePath + ".lock";
            Directory.CreateDirectory(dir);

            // Simulate another process holding the exclusive lock file.
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = await Assert.ThrowsAsync<DraftPersistenceException>(() => store.CreateAsync("X", 80));
                Assert.Equal(DraftPersistenceError.LockTimeout, ex.Error);
            }

            // Once released, the write succeeds.
            var created = await store.CreateAsync("X", 80);
            Assert.Equal("X", created.Name);
        }
        finally { DeleteDir(dir); }
    }
}
