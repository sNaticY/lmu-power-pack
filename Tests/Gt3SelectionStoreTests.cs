#nullable enable

using System;
using System.IO;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Persistence.Tests;

public class Gt3SelectionStoreTests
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

    // ---- select / reload ----

    [Fact]
    public async Task Select_then_reload_survives_reopen()
    {
        var dir = NewTempDir();
        try
        {
            var store = new Gt3SelectionStore(dir);
            var car = await store.SelectAsync(Gt3Catalog.FordMustang);
            Assert.Equal(Gt3Catalog.FordMustang, car.Id);

            var reloaded = await new Gt3SelectionStore(dir).LoadAsync();
            Assert.Equal(Gt3SelectionStore.CurrentSchemaVersion, reloaded.SchemaVersion);
            Assert.Equal(Gt3Catalog.FordMustang, reloaded.SelectedCarId!.Value);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Load_without_file_returns_empty_selection()
    {
        var dir = NewTempDir();
        try
        {
            var sel = await new Gt3SelectionStore(dir).LoadAsync();
            Assert.Equal(Gt3SelectionStore.CurrentSchemaVersion, sel.SchemaVersion);
            Assert.Null(sel.SelectedCarId);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Clear_removes_selection_and_persists()
    {
        var dir = NewTempDir();
        try
        {
            var store = new Gt3SelectionStore(dir);
            await store.SelectAsync(Gt3Catalog.FordMustang);
            await store.ClearAsync();

            var reloaded = await new Gt3SelectionStore(dir).LoadAsync();
            Assert.Null(reloaded.SelectedCarId);
        }
        finally { DeleteDir(dir); }
    }

    // ---- invalid id / no ownership persisted ----

    [Fact]
    public async Task Unknown_car_id_rejected_without_writing()
    {
        var dir = NewTempDir();
        try
        {
            var store = new Gt3SelectionStore(dir);
            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(
                () => store.SelectAsync(new Gt3CarId("not-a-real-car")));
            Assert.Equal(Gt3PersistenceError.InvalidInput, ex.Error);
            Assert.False(File.Exists(store.FilePath));
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Selection_is_global_and_uses_its_own_file_never_the_draft_snapshot()
    {
        var dir = NewTempDir();
        try
        {
            var store = new Gt3SelectionStore(dir);
            await store.SelectAsync(Gt3Catalog.FordMustang);

            Assert.True(File.Exists(store.FilePath));
            Assert.Equal("gt3-selection.json", Path.GetFileName(store.FilePath));
            Assert.False(File.Exists(Path.Combine(dir, DraftCareerStore.DefaultFileName)));

            // The file records only the selection and schema version — no ownership claims.
            var json = File.ReadAllText(store.FilePath);
            Assert.Contains("\"selectedCarId\"", json);
            Assert.Contains("\"schemaVersion\"", json);
            Assert.DoesNotContain("owned", json);
            Assert.DoesNotContain("careerId", json);
        }
        finally { DeleteDir(dir); }
    }

    // ---- corrupt / unknown schema fails closed ----

    [Fact]
    public async Task Malformed_json_fails_closed()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, Gt3SelectionStore.DefaultFileName), "{ not json");

            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(
                () => new Gt3SelectionStore(dir).LoadAsync());
            Assert.Equal(Gt3PersistenceError.CorruptFile, ex.Error);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Unknown_schema_version_fails_without_overwriting()
    {
        var dir = NewTempDir();
        try
        {
            const string json = "{\"schemaVersion\": 999, \"selectedCarId\": null}";
            var path = Path.Combine(dir, Gt3SelectionStore.DefaultFileName);
            File.WriteAllText(path, json);

            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(
                () => new Gt3SelectionStore(dir).LoadAsync());
            Assert.Equal(Gt3PersistenceError.UnknownSchemaVersion, ex.Error);
            Assert.Equal(json, File.ReadAllText(path)); // untouched
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Corrupt_selected_car_id_fails_closed()
    {
        var dir = NewTempDir();
        try
        {
            const string json = "{\"schemaVersion\": 1, \"selectedCarId\": \"not-a-real-car\"}";
            var path = Path.Combine(dir, Gt3SelectionStore.DefaultFileName);
            File.WriteAllText(path, json);

            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(
                () => new Gt3SelectionStore(dir).LoadAsync());
            Assert.Equal(Gt3PersistenceError.CorruptFile, ex.Error);
            Assert.Equal(json, File.ReadAllText(path)); // untouched
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task Ownership_fields_are_rejected_not_persisted()
    {
        // "No saving ownership as proven": a file that tries to carry ownership claims is rejected.
        var dir = NewTempDir();
        try
        {
            const string json = "{\"schemaVersion\": 1, \"selectedCarId\": \"ford-mustang-gt3\", \"ownedCars\": [\"ford-mustang-gt3\"]}";
            var path = Path.Combine(dir, Gt3SelectionStore.DefaultFileName);
            File.WriteAllText(path, json);

            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(
                () => new Gt3SelectionStore(dir).LoadAsync());
            Assert.Equal(Gt3PersistenceError.CorruptFile, ex.Error);
            Assert.Equal(json, File.ReadAllText(path)); // untouched
        }
        finally { DeleteDir(dir); }
    }

    // ---- interrupted write preserves previous ----

    private sealed class FailingStore : Gt3SelectionStore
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
    public async Task Interrupted_write_preserves_previous_selection()
    {
        var dir = NewTempDir();
        try
        {
            var store = new Gt3SelectionStore(dir);
            await store.SelectAsync(Gt3Catalog.FordMustang);
            var before = File.ReadAllText(store.FilePath);

            var failing = new FailingStore(dir, () => true);
            var ex = await Assert.ThrowsAsync<Gt3PersistenceException>(() => failing.ClearAsync());
            Assert.Equal(Gt3PersistenceError.WriteFailed, ex.Error);

            Assert.Equal(before, File.ReadAllText(store.FilePath)); // untouched
        }
        finally { DeleteDir(dir); }
    }

    // ---- current draft schema untouched ----

    [Fact]
    public async Task Draft_career_schema_is_untouched_by_gt3_store()
    {
        var dir = NewTempDir();
        try
        {
            var draft = new DraftCareerStore(dir);
            await draft.CreateAsync("A", 80);
            var draftBefore = File.ReadAllText(draft.FilePath);

            var gt3 = new Gt3SelectionStore(dir);
            await gt3.SelectAsync(Gt3Catalog.FordMustang);

            Assert.NotEqual(draft.FilePath, gt3.FilePath);
            Assert.Equal(draftBefore, File.ReadAllText(draft.FilePath)); // unchanged
        }
        finally { DeleteDir(dir); }
    }
}
