using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Compatibility;

/// <summary>
/// Pins one synthetic receipt built by the existing harness. The identities that feed the receipt
/// are fixed in <see cref="CompatibilityFixture"/>, so these are hardcoded expectations from current
/// behavior, not a second evaluation of the production fingerprint helper.
/// </summary>
public sealed class SettlementReceiptGoldenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "career-compat-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Fixed_synthetic_receipt_fingerprints_match_goldens_and_reload_byte_identical()
    {
        var run = await CompatibilityFixture.CreateRunAsync(_root);
        var receipt = await CompatibilityFixture.SettleAsync(run);

        Assert.Equal(CompatibilityFixture.FactsDigestGolden, receipt.FactsDigest);
        Assert.Equal(CompatibilityFixture.RequestFingerprintGolden, receipt.RequestFingerprint);
        Assert.Equal(CompatibilityFixture.Now.AddMinutes(2), receipt.SettledAtUtc);
        Assert.Equal(CompatibilityFixture.RaceSession, receipt.SessionId);
        Assert.Equal(CompatibilityFixture.Attempt, receipt.AttemptId);

        var bytes = await File.ReadAllBytesAsync(run.SnapshotPath);
        var reloaded = (await new OfficialCareerStore(run.Directory).LoadAsync(CompatibilityFixture.Career))!;
        var persisted = Assert.Single(reloaded.Settlements);
        Assert.Equal(CompatibilityFixture.FactsDigestGolden, persisted.FactsDigest);
        Assert.Equal(CompatibilityFixture.RequestFingerprintGolden, persisted.RequestFingerprint);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(run.SnapshotPath));

        // A second consecutive load must also leave the snapshot bytes untouched.
        _ = await new OfficialCareerStore(run.Directory).LoadAsync(CompatibilityFixture.Career);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(run.SnapshotPath));
        Assert.NotEmpty(reloaded.SafetyLedger);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
