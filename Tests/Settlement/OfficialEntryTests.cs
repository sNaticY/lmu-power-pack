using System.Diagnostics;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialEntryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Temp", "opencode", "official-entry-tests", Guid.NewGuid().ToString("N"));
    private static readonly CareerId A = new("career-a");
    private static readonly CareerId B = new("career-b");
    private static readonly EventId Event = new("single");
    private static readonly DateTime Now = new(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);

    private static EventDefinition Definition(IReadOnlyList<StageDefinition>? stages = null) => new(
        Event, "Single", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
        stages ?? [new StageDefinition(new StageId("stage-1"), "Round", [new(new StableGoalId("finish"), "Finish")])
        { RaceInfo = new StageRaceInfo("Venue", "Race", 15) }], []);

    private static OfficialEntryService Service(OfficialCareerStore store, EventDefinition? definition = null) =>
        new(store, new ContentCatalog([definition ?? Definition()]), () => Now);

    private static Task<OfficialEntryResult> Begin(OfficialEntryService service, CareerId? id = null, long revision = 0) =>
        service.BeginAsync(id ?? A, Event, [SessionKind.Qualifying, SessionKind.Race], "rules-v0.5", revision);

    [Fact]
    public async Task New_formal_career_roundtrips_without_importing_draft()
    {
        var draft = new DraftCareerStore(_dir);
        await draft.CreateAsync("Draft", 80);
        var before = await File.ReadAllBytesAsync(draft.FilePath);
        var store = new OfficialCareerStore(_dir);
        var created = await store.CreateAsync(A);
        Assert.False(created.Career.OwnershipConfirmed);
        Assert.Equal(2.5m, created.Safety.GradeScore);
        Assert.Empty(created.Career.ClaimedGoals);
        Assert.Empty(created.SafetyLedger);
        Assert.Null(created.ActiveBinding);
        Assert.Equal(before, await File.ReadAllBytesAsync(draft.FilePath));
        Assert.Single((await draft.LoadAsync()).Slots!);
        Assert.NotNull(await new OfficialCareerStore(_dir).LoadAsync(A));
        Assert.Null(await store.LoadAsync(B));
        Assert.IsType<OfficialEntryResult.Locked>(await Begin(Service(store)));
    }

    [Fact]
    public async Task Binding_is_durable_before_caller_can_perform_side_effect_and_survives_restart()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(store)));
        // A fake caller's first side effect can only observe an already committed binding.
        var observed = await new OfficialCareerStore(_dir).LoadAsync(A);
        Assert.Equal(bound.Binding.AttemptId, observed!.Career.ActiveAttempt!.Id);
        Assert.Equal(bound.Binding.Sessions.Select(s => s.SessionId), observed.ActiveBinding!.Sessions.Select(s => s.SessionId));
        Assert.Equal(1, observed.Revision);
        Assert.Equal(Now, observed.ActiveBinding.BoundAtUtc);
        Assert.Equal(OfficialEntryIntent.LoadWeekend, observed.ActiveBinding.Intent);
        Assert.Equal(A, observed.ActiveBinding.CareerId);
        Assert.Equal("rules-v0.5", observed.ActiveBinding.Content.RulesVersion);
        Assert.Empty(observed.Career.ClaimedGoals);
        Assert.Empty(observed.Safety.History);
        Assert.Empty(observed.SafetyLedger);
        Assert.Equal(2.5m, observed.Safety.GradeScore);
        Assert.Equal(0, (await ReadBackup(store)).Revision);
    }

    private static async Task<OfficialCareerSnapshot> ReadBackup(OfficialCareerStore store)
    {
        // Read a backup through an isolated store, never promote it into the authoritative store.
        var backupStore = new OfficialCareerStore(Path.Combine(store.DirectoryPath, "backup-check"));
        Directory.CreateDirectory(Path.GetDirectoryName(backupStore.SnapshotPath(A))!);
        File.Copy(store.SnapshotPath(A) + ".bak", backupStore.SnapshotPath(A));
        return (await backupStore.LoadAsync(A))!;
    }

    [Fact]
    public async Task Frozen_content_does_not_alias_authored_lists_or_ownership_sets()
    {
        var goals = new List<GoalDefinition> { new(new StableGoalId("goal"), "Original", 2) };
        var stages = new List<StageDefinition> { new(new StageId("stage"), "Round", goals) { RaceInfo = new("Original venue", "Race", 15) } };
        var cars = new HashSet<string> { "gt3" };
        var definition = Definition(stages) with { Ownership = OwnershipRequirements.Of(cars: cars) };
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Of(cars: ["gt3"]));
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(store, definition)));
        goals.Clear();
        stages.Clear();
        cars.Clear();
        var loaded = (await store.LoadAsync(A))!.ActiveBinding!;
        Assert.Equal(2, Assert.Single(Assert.Single(loaded.Content.Stages).Goals).Stars);
        Assert.Equal("Original venue", loaded.Content.Stages[0].RaceInfo!.Venue);
        Assert.Equal("gt3", Assert.Single(loaded.Content.Ownership.Cars));
        Assert.Single(bound.Binding.Content.Stages);
    }

    [Fact]
    public async Task Separate_instances_compete_under_one_global_lock_and_switching_career_cannot_rebind()
    {
        var first = new OfficialCareerStore(_dir);
        var second = new OfficialCareerStore(_dir);
        await first.CreateAsync(A, Ownership.Empty);
        await first.CreateAsync(B, Ownership.Empty);
        var results = await Task.WhenAll(Begin(Service(first), A), Begin(Service(second), B));
        var bound = Assert.Single(results.OfType<OfficialEntryResult.Bound>());
        var busy = Assert.Single(results.OfType<OfficialEntryResult.Busy>());
        Assert.Equal(bound.Binding.CareerId, busy.OwnerCareerId);
        Assert.Equal(bound.Binding.AttemptId, busy.AttemptId);
        var all = await new OfficialCareerStore(_dir).LoadAllAsync();
        Assert.Single(all, s => s.ActiveBinding != null);
        Assert.Equal(bound.Binding.Sessions.Select(s => s.SessionId),
            all.Single(s => s.Career.Id == bound.Binding.CareerId).ActiveBinding!.Sessions.Select(s => s.SessionId));
    }

    [Fact]
    public async Task Same_career_retry_keeps_identity_and_does_not_rewrite_snapshot()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(store)));
        var bytes = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        var busy = Assert.IsType<OfficialEntryResult.Busy>(await Begin(Service(store), revision: 1));
        Assert.Equal(bound.Binding.AttemptId, busy.AttemptId);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
        var stale = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store)));
        Assert.Equal(OfficialPersistenceError.Conflict, stale.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_failure_leaves_old_or_complete_new_snapshot(bool afterPromotion)
    {
        var store = new FailingStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var old = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        store.Fail = true;
        store.AfterPromotion = afterPromotion;
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store)));
        Assert.Equal(OfficialPersistenceError.WriteFailed, error.Error);
        Assert.Contains(store.SnapshotPath(A), error.Message);
        Assert.Contains("promoting snapshot", error.Message);
        var reopened = new OfficialCareerStore(_dir);
        var loaded = (await reopened.LoadAsync(A))!;
        Assert.Equal(afterPromotion ? 1 : 0, loaded.Revision);
        Assert.Empty(loaded.Career.ClaimedGoals);
        Assert.Empty(loaded.Safety.History);
        if (afterPromotion)
        {
            Assert.Equal(2, loaded.ActiveBinding!.Sessions.Length);
            Assert.Equal(loaded.ActiveBinding.AttemptId, loaded.Career.ActiveAttempt!.Id);
            Assert.IsType<OfficialEntryResult.Busy>(await Begin(Service(reopened), revision: 1));
        }
        else
        {
            Assert.Null(loaded.ActiveBinding);
            Assert.Equal(old, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
        }
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(store.SnapshotPath(A))!, "*.tmp-*"));
    }

    [Theory]
    [InlineData("schemaVersion", "999", OfficialPersistenceError.UnknownSchemaVersion)]
    [InlineData("unexpectedReward", "1", OfficialPersistenceError.CorruptFile)]
    [InlineData("activeAttempt", "{}", OfficialPersistenceError.CorruptFile)]
    [InlineData("safety", "null", OfficialPersistenceError.CorruptFile)]
    public async Task Damaged_or_unknown_other_career_blocks_entry_without_reset(string field, string json, OfficialPersistenceError expected)
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        await store.CreateAsync(B, Ownership.Empty);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(store.SnapshotPath(B)))!;
        node[field] = JsonNode.Parse(json);
        await File.WriteAllTextAsync(store.SnapshotPath(B), node.ToJsonString());
        var before = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        var damaged = await File.ReadAllBytesAsync(store.SnapshotPath(B));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store)));
        Assert.Equal(expected, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(store.SnapshotPath(B)));
    }

    [Fact]
    public async Task Conflicting_active_snapshots_block_all_entry()
    {
        var left = new OfficialCareerStore(_dir);
        var right = new OfficialCareerStore(Path.Combine(_dir, "isolated"));
        await left.CreateAsync(A, Ownership.Empty);
        await right.CreateAsync(B, Ownership.Empty);
        var leftBound = Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(left), A));
        var rightBound = Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(right), B));
        File.Copy(right.SnapshotPath(B), left.SnapshotPath(B));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => left.LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Contains(A.Value, error.Message);
        Assert.Contains(B.Value, error.Message);
        Assert.Contains(leftBound.Binding.AttemptId.Value, error.Message);
        Assert.Contains(rightBound.Binding.AttemptId.Value, error.Message);
    }

    [Fact]
    public async Task Missing_required_field_and_mismatched_binding_are_not_defaulted()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        await Begin(Service(store));
        var original = await File.ReadAllTextAsync(store.SnapshotPath(A));
        var node = JsonNode.Parse(original)!;
        node.AsObject().Remove("ownershipConfirmed");
        await File.WriteAllTextAsync(store.SnapshotPath(A), node.ToJsonString());
        Assert.Equal(OfficialPersistenceError.CorruptFile,
            (await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync())).Error);
        node = JsonNode.Parse(original)!;
        node["activeBinding"]!["careerId"]!["value"] = "other";
        await File.WriteAllTextAsync(store.SnapshotPath(A), node.ToJsonString());
        Assert.Equal(OfficialPersistenceError.CorruptFile,
            (await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync())).Error);
    }

    [Fact]
    public async Task Unsupported_championship_practice_duplicate_sessions_and_unknown_event_do_not_bind()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        Assert.IsType<OfficialEntryResult.Invalid>(await Begin(Service(store, Definition() with { Type = EventType.Championship })));
        var service = Service(store);
        Assert.IsType<OfficialEntryResult.Invalid>(await service.BeginAsync(A, Event, [SessionKind.Practice], "v1", 0));
        Assert.IsType<OfficialEntryResult.Invalid>(await service.BeginAsync(A, Event, [SessionKind.Race, SessionKind.Race], "v1", 0));
        Assert.IsType<OfficialEntryResult.Invalid>(await service.BeginAsync(A, new EventId("missing"), [SessionKind.Race], "v1", 0));
        Assert.Null((await store.LoadAsync(A))!.ActiveBinding);
        Assert.Equal(0, (await store.LoadAsync(A))!.Revision);
    }

    [Fact]
    public async Task Career_ids_cannot_escape_directory_or_collide_by_case()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(new CareerId("../A"));
        await store.CreateAsync(new CareerId("../a"));
        Assert.Equal(2, (await store.LoadAllAsync()).Count);
        Assert.NotEqual(store.SnapshotPath(new("../A")), store.SnapshotPath(new("../a")));
    }

    [Fact]
    public async Task Separate_process_exclusive_lock_prevents_entry_until_released()
    {
        var store = new OfficialCareerStore(_dir, TimeSpan.FromMilliseconds(150));
        await store.CreateAsync(A, Ownership.Empty);
        var ready = Path.Combine(_dir, "lock-ready");
        var release = Path.Combine(_dir, "lock-release");
        static string Quote(string path) => "'" + path.Replace("'", "''") + "'";
        var script = $"$f=[System.IO.File]::Open({Quote(store.LockFilePath)},'OpenOrCreate','ReadWrite','None'); " +
            $"try {{ [System.IO.File]::WriteAllText({Quote(ready)},'ready'); $t=[System.Diagnostics.Stopwatch]::StartNew(); " +
            $"while (!(Test-Path {Quote(release)}) -and $t.Elapsed.TotalSeconds -lt 15) {{ Start-Sleep -Milliseconds 20 }} }} finally {{ $f.Dispose() }}";
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        using var child = Process.Start(start)!;
        try
        {
            var timer = Stopwatch.StartNew();
            while (!File.Exists(ready) && !child.HasExited && timer.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(25);
            Assert.True(File.Exists(ready), "Child process failed to acquire the formal writer lock.");
            var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store)));
            Assert.Equal(OfficialPersistenceError.LockTimeout, error.Error);
            Assert.Contains(store.LockFilePath, error.Message);
        }
        finally
        {
            await File.WriteAllTextAsync(release, "release");
            await child.WaitForExitAsync();
        }
        Assert.Equal(0, child.ExitCode);
        Assert.IsType<OfficialEntryResult.Bound>(await Begin(Service(store)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clearing_both_activity_headers_cannot_hide_unfinished_activity(bool removeEventMarker)
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        await store.CreateAsync(B, Ownership.Empty);
        await Begin(Service(store));
        var node = JsonNode.Parse(await File.ReadAllTextAsync(store.SnapshotPath(A)))!;
        node["activeAttempt"] = null;
        node["activeBinding"] = null;
        // Stage facts alone must also block if the event-level marker was lost.
        if (removeEventMarker) node["participation"] = new JsonArray();
        await File.WriteAllTextAsync(store.SnapshotPath(A), node.ToJsonString());
        var a = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        var b = await File.ReadAllBytesAsync(store.SnapshotPath(B));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store), B));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(a, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
        Assert.Equal(b, await File.ReadAllBytesAsync(store.SnapshotPath(B)));
    }

    [Fact]
    public async Task Missing_authoritative_snapshot_is_not_ignored_when_backup_proves_it_existed()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        await store.CreateAsync(B, Ownership.Empty);
        await Begin(Service(store));
        // Delete only this test's snapshot, simulating damage. Do not silently restore .bak.
        File.Delete(store.SnapshotPath(A));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => Begin(Service(store), B));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.False(File.Exists(store.SnapshotPath(A)));
        Assert.True(File.Exists(store.SnapshotPath(A) + ".bak"));
    }

    [Fact]
    public async Task Duplicate_json_properties_are_rejected_instead_of_last_value_wins()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var original = await File.ReadAllTextAsync(store.SnapshotPath(A));
        await File.WriteAllTextAsync(store.SnapshotPath(A), original.Replace("\"revision\": 0", "\"revision\": 99, \"revision\": 0"));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Unreadable_snapshot_names_file_and_stage_and_retries_after_repair()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var path = store.SnapshotPath(A);
        var valid = await File.ReadAllBytesAsync(path);
        await File.WriteAllTextAsync(path, "{ \"schemaVersion\": 2, \"revision\": ");

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Contains(path, error.Message);
        Assert.Contains("deserializing JSON", error.Message);

        await File.WriteAllBytesAsync(path, valid);
        var loaded = Assert.Single(await store.LoadAllAsync());
        Assert.Equal(A, loaded.Career.Id);
    }

    [Fact]
    public async Task Invalid_snapshot_names_career_file_and_validation_stage()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        var path = store.SnapshotPath(A);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        node["revision"] = JsonValue.Create(-1);
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Contains(A.Value, error.Message);
        Assert.Contains(path, error.Message);
        Assert.Contains("validating snapshot", error.Message);
    }

    [Fact]
    public async Task Frozen_content_fingerprint_mismatch_blocks_read_without_rewriting()
    {
        var store = new OfficialCareerStore(_dir);
        await store.CreateAsync(A, Ownership.Empty);
        await Begin(Service(store));
        var node = JsonNode.Parse(await File.ReadAllTextAsync(store.SnapshotPath(A)))!;
        node["activeBinding"]!["content"]!["rulesVersion"] = "different-rules";
        await File.WriteAllTextAsync(store.SnapshotPath(A), node.ToJsonString());
        var before = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
    }

    private sealed class FailingStore(string directory) : OfficialCareerStore(directory)
    {
        public bool Fail { get; set; }
        public bool AfterPromotion { get; set; }
        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            if (Fail && !AfterPromotion) throw new IOException("Injected before promotion");
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (Fail) throw new IOException("Injected after promotion");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
