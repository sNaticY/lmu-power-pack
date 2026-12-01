using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Compatibility;

/// <summary>
/// Compatibility fences around the formal snapshot schema. These pin what is rejected, what is not
/// rewritten, and that a new formal career stays plain schema 1. No production path is changed.
/// </summary>
public sealed class StoreCompatibilityFenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "career-compat-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Receipt_missing_required_sessions_stays_corrupt_without_rewrite()
    {
        var run = await CompatibilityFixture.CreateRunAsync(_root);
        await CompatibilityFixture.SettleAsync(run);
        var path = run.SnapshotPath;
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var receipt = node["settlements"]![0]!.AsObject();
        Assert.True(receipt.Remove("requiredSessions"));
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var edited = await File.ReadAllBytesAsync(path);

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(run.Directory).LoadAsync(CompatibilityFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Contains("settlement", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(edited, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Non_synthetic_snapshot_with_settlement_state_is_rejected_without_rewrite()
    {
        var source = await CompatibilityFixture.CreateRunAsync(_root);
        var beforeSettlement = JsonNode.Parse(await File.ReadAllTextAsync(source.SnapshotPath))!;
        var plan = beforeSettlement["syntheticGoalPlan"]!.DeepClone();

        var receipt = await CompatibilityFixture.SettleAsync(source);
        var settled = JsonNode.Parse(await File.ReadAllTextAsync(source.SnapshotPath))!;
        var receipts = settled["settlements"]!.DeepClone();
        Assert.NotNull(receipt);

        var formalDirectory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(formalDirectory);
        var formal = new OfficialCareerStore(formalDirectory);
        await formal.CreateAsync(CompatibilityFixture.Career, Ownership.Empty);
        var path = formal.SnapshotPath(CompatibilityFixture.Career);
        var original = await File.ReadAllTextAsync(path);

        async Task AssertRejected(Action<JsonObject> inject)
        {
            var node = JsonNode.Parse(original)!.AsObject();
            inject(node);
            await File.WriteAllTextAsync(path, node.ToJsonString());
            var edited = await File.ReadAllBytesAsync(path);
            var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                new OfficialCareerStore(formalDirectory).LoadAsync(CompatibilityFixture.Career));
            Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
            // Rejection is a read failure, never a silent migration or cleanup.
            Assert.Equal(edited, await File.ReadAllBytesAsync(path));
        }

        await AssertRejected(node => node["settlements"] = receipts);
        await AssertRejected(node => node["syntheticGoalPlan"] = plan.DeepClone());
    }

    [Fact]
    public async Task Plain_new_formal_career_reads_as_schema_one_byte_identical()
    {
        var directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new OfficialCareerStore(directory);
        await store.CreateAsync(CompatibilityFixture.Career, Ownership.Empty);
        var path = store.SnapshotPath(CompatibilityFixture.Career);
        var bytes = await File.ReadAllBytesAsync(path);

        using (var document = JsonDocument.Parse(bytes))
        {
            var root = document.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.False(root.TryGetProperty("finality", out _));
            Assert.False(root.GetProperty("syntheticFixture").GetBoolean());
            Assert.Empty(root.GetProperty("settlements").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("syntheticGoalPlan").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("activeExecution").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("activeBinding").ValueKind);
        }

        var loaded = (await new OfficialCareerStore(directory).LoadAsync(CompatibilityFixture.Career))!;
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.False(loaded.SyntheticFixture);
        Assert.Empty(loaded.Settlements);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        _ = await new OfficialCareerStore(directory).LoadAsync(CompatibilityFixture.Career);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Review_with_unknown_reader_version_is_rejected_without_rewrite()
    {
        var run = await CompatibilityFixture.CreateRunAsync(_root);
        var snapshot = (await run.Store.LoadAsync(CompatibilityFixture.Career))!;
        var review = Assert.Single(snapshot.Reviews);
        await run.Reviews.VerifyAsync(CompatibilityFixture.Career, review.Id, snapshot.Revision);
        var verified = (await run.Store.LoadAsync(CompatibilityFixture.Career))!;
        Assert.Equal("lmu-review-v1", Assert.Single(verified.Reviews).Evaluation!.ReaderVersion);

        var path = run.SnapshotPath;
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        node["reviews"]![0]!["evaluation"]!["readerVersion"] = "lmu-review-v2";
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var edited = await File.ReadAllBytesAsync(path);

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(run.Directory).LoadAsync(CompatibilityFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Contains("review evaluation", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(edited, await File.ReadAllBytesAsync(path));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
