using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Compatibility;

/// <summary>
/// Pins the frozen authored-content digest. A nullable field added to the payload without being
/// omitted when null would move every legacy ContentSha256 and invalidate stored bindings.
/// </summary>
public sealed class ContentDigestGoldenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "career-compat-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Fixed_legacy_content_digest_matches_golden_and_the_bound_snapshot()
    {
        var directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new OfficialCareerStore(directory);
        await store.CreateSyntheticAsync(CompatibilityFixture.Career, CompatibilityFixture.Owned);

        var frozen = FrozenOfficialEvent.Capture(CompatibilityFixture.Definition, CompatibilityFixture.RulesVersion);
        Assert.Equal(CompatibilityFixture.ContentDigestGolden, OfficialCareerStore.ContentFingerprint(frozen));

        var entry = new OfficialEntryService(store, CompatibilityFixture.Catalog, () => CompatibilityFixture.Now);
        var before = (await store.LoadAsync(CompatibilityFixture.Career))!;
        var bound = Assert.IsType<OfficialEntryResult.Bound>(await entry.BeginAsync(
            CompatibilityFixture.Career, CompatibilityFixture.Event, [SessionKind.Race],
            CompatibilityFixture.RulesVersion, before.Revision));
        Assert.Equal(CompatibilityFixture.ContentDigestGolden, bound.Binding.ContentSha256);

        // The digest survives serialization unchanged.
        var reloaded = (await new OfficialCareerStore(directory).LoadAsync(CompatibilityFixture.Career))!;
        var persisted = reloaded.ActiveBinding!;
        Assert.Equal(CompatibilityFixture.ContentDigestGolden, persisted.ContentSha256);
        Assert.Equal(CompatibilityFixture.ContentDigestGolden, OfficialCareerStore.ContentFingerprint(persisted.Content));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
