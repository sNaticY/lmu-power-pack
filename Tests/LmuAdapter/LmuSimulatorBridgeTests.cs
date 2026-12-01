using System.Net;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

public sealed class LmuSimulatorBridgeTests : IDisposable
{
    private readonly string _tempRoot;

    public LmuSimulatorBridgeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lmu-bridge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private string ResultsDirectory
    {
        get
        {
            var dir = Path.Combine(_tempRoot, "UserData", "Log", "Results");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>A transport-level failure (never reaches the game) must read as "not running".</summary>
    private sealed class ThrowingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("connection refused");
        }
    }

    /// <summary>Always answers 503 with a JSON body, like the game's menus do.</summary>
    private sealed class ServiceUnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":"not in a session"}""", Encoding.UTF8, "application/json"),
            });
    }

    private sealed class NativeIdentityHandler(long? nativeId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(nativeId is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(nativeId is null ? "{}" : $"{{\"uniqueSessionID\":{nativeId}}}",
                    Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task Manual_check_without_a_result_returns_without_REST_polling()
    {
        var handler = new ThrowingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) };
        var bridge = new LmuSimulatorBridge(new LmuRestClient(client), () => _tempRoot);
        var expected = new LmuSessionExpectation(SessionKind.Race, "track", "car", TimeSpan.FromMinutes(10),
            DateTime.MinValue, ResultsRoot: ResultsDirectory, CheckOnce: true);
        await Assert.ThrowsAsync<LmuResultNotReadyException>(() => bridge.AwaitSessionResultAsync(expected, default));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(123L, false, true)]
    [InlineData(456L, true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public async Task NativeResultRequiresTheBoundWeekendOrItsPersistedLoadAssociation(long? currentId, bool knownLoad, bool accepted)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml");
        File.Copy(fixture, Path.Combine(ResultsDirectory, "race.xml"));
        var timestamp = new DateTime(2025, 1, 22, 12, 0, 0);
        var bridge = new LmuSimulatorBridge(new LmuRestClient(new HttpClient(new NativeIdentityHandler(currentId))
            { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) }), () => _tempRoot);
        var expectation = new LmuSessionExpectation(SessionKind.Race, "track", "63_25_IRON3E8BB8AD",
            TimeSpan.FromMinutes(10), DateTime.MinValue, NativeSessionId: 123,
            NativeLoadWindow: knownLoad ? new(timestamp.ToUniversalTime().AddSeconds(-1), timestamp.ToUniversalTime().AddSeconds(1)) : null);

        if (accepted)
        {
            var collected = await bridge.AwaitSessionResultAsync(expectation, CancellationToken.None);
            Assert.Equal(123, collected.Evidence.NativeSessionId);
            Assert.Equal(timestamp, collected.Evidence.HeaderTimestamp);
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.AwaitSessionResultAsync(expectation, CancellationToken.None));
    }

    [Fact]
    public async Task ProbeAsyncReportsNotRunningOnATransportFailure()
    {
        var client = new LmuRestClient(new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) });
        var bridge = new LmuSimulatorBridge(client, () => _tempRoot);

        var status = await bridge.ProbeAsync(CancellationToken.None);

        Assert.False(status.Running);
        Assert.Equal("connection refused", status.Detail);
    }

    [Fact]
    public async Task ProbeAsyncReportsRunningWhenTheGameAnswers503()
    {
        // A 503 with a JSON body is the game's normal answer from the menus — it proves the game
        // is up, not down.
        var client = new LmuRestClient(new HttpClient(new ServiceUnavailableHandler()) { BaseAddress = new Uri(LmuRestClient.DefaultBaseAddress) });
        var bridge = new LmuSimulatorBridge(client, () => _tempRoot);

        var status = await bridge.ProbeAsync(CancellationToken.None);

        Assert.True(status.Running);
    }

    [Fact]
    public async Task CollectsEvidenceWithHashAndProvenance()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml");
        var written = Path.Combine(ResultsDirectory, "race-multiclass.xml");
        File.Copy(fixture, written);

        var bridge = new LmuSimulatorBridge(LmuRestClient.CreateDefault(), () => _tempRoot);
        var expectation = new LmuSessionExpectation(
            SessionKind.Race,
            TrackAssetId: "track-hex",
            CarAssetId: "63_25_IRON3E8BB8AD",
            Length: TimeSpan.FromMinutes(10),
            NotBefore: DateTime.MinValue);

        var collected = await bridge.AwaitSessionResultAsync(expectation, CancellationToken.None);

        // Mapped result: class win, 8 player incidents.
        Assert.Equal(1, collected.Result.FinishPosition);
        Assert.False(collected.Result.DidNotFinish);
        Assert.Equal(8, collected.Result.IncidentCount);

        // Evidence provenance: the exact bytes that were parsed, hashed for phase-2 archive/reparse.
        var evidence = collected.Evidence;
        Assert.Equal(written, evidence.Path);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(written))), evidence.Sha256);
        Assert.Equal(new FileInfo(written).Length, evidence.Length);
        Assert.Equal("1.4000", evidence.GameVersion);
        Assert.Equal("Race", evidence.SessionTag);
        Assert.Equal(new DateTime(2025, 1, 22, 12, 0, 0), evidence.HeaderTimestamp);
        Assert.Equal(new FileInfo(written).LastWriteTimeUtc, evidence.LastWriteTimeUtc);

        // Post-checks: no resolved track names (fresh bridge) → Unverified, never Verified; the
        // car/session/length that can be compared read back as Verified.
        Assert.Contains(collected.PostChecks, c => c is { Name: "Track", Status: LmuCheckStatus.Unverified });
        Assert.Contains(collected.PostChecks, c => c is { Name: "Car", Status: LmuCheckStatus.Verified });
        Assert.Contains(collected.PostChecks, c => c is { Name: "Session", Status: LmuCheckStatus.Verified });
        Assert.Contains(collected.PostChecks, c => c is { Name: "Length", Status: LmuCheckStatus.Verified });
    }
}
