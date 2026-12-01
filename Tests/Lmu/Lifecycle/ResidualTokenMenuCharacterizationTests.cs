using System.Net;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using Xunit;

namespace LMUPowerPack.Tests.Lmu.Lifecycle;

// Regression from the 2026-10-28 live exit: RACE1 persists through RESTART/POST/SETUP.
// Conservative activity policy: only DYN + explicit loading=false is an active candidate.
public sealed class ResidualTokenMenuCharacterizationTests
{
    [Theory]
    [InlineData("GSTATE_DYN", LmuSessionPhase.Race)]
    [InlineData("GSTATE_RESTART", LmuSessionPhase.Unknown)]
    [InlineData("GSTATE_POST", LmuSessionPhase.Unknown)]
    [InlineData("GSTATE_SETUP", LmuSessionPhase.Unknown)]
    public async Task Residual_race_token_requires_verified_active_state(string gameState, LmuSessionPhase expected)
    {
        var at = StartedAt.AddSeconds(1);
        var observation = await ObserveAsync("RACE1", gameState, at);

        Assert.Equal(expected, observation.Phase);
        Assert.Equal("RACE1", observation.SessionToken);
        Assert.Equal(at, observation.ObservedAtUtc);
    }

    [Fact]
    public async Task Active_qualifying_then_active_race_still_proves_transition()
    {
        await using var capture = NewCapture();
        capture.Append(await ObserveAsync("QUALIFY1", "GSTATE_DYN", StartedAt.AddSeconds(1)));
        var raceAt = StartedAt.AddSeconds(2);
        capture.Append(await ObserveAsync("RACE1", "GSTATE_DYN", raceAt));

        var proof = capture.BuildProof(Context());
        Assert.Equal(QToRaceLifecycleState.Observed, proof.State);
        Assert.Equal(raceAt, proof.RaceObservation!.ObservedAtUtc);
    }

    [Fact]
    public async Task Residual_race_before_qualifying_cannot_prove_ordered_transition()
    {
        await using var capture = NewCapture();
        capture.Append(await ObserveAsync("RACE1", "GSTATE_SETUP", StartedAt.AddSeconds(1)));
        capture.Append(await ObserveAsync("QUALIFY1", "GSTATE_DYN", StartedAt.AddSeconds(2)));

        Assert.Equal(QToRaceLifecycleState.Unknown, capture.BuildProof(Context()).State);
    }

    [Fact]
    public async Task Menu_race_token_after_qualifying_cannot_prove_active_race()
    {
        await using var capture = NewCapture();
        capture.Append(await ObserveAsync("QUALIFY1", "GSTATE_DYN", StartedAt.AddSeconds(1)));
        capture.Append(await ObserveAsync("RACE1", "GSTATE_SETUP", StartedAt.AddSeconds(2)));

        // Synthetic adversarial sequence: not a claim this Q-to-menu transition occurred live.
        Assert.Equal(QToRaceLifecycleState.Unknown, capture.BuildProof(Context()).State);
    }

    [Fact]
    public async Task Menu_after_active_race_blocks_proof_instead_of_replacing_race_observation()
    {
        await using var capture = NewCapture();
        capture.Append(await ObserveAsync("QUALIFY1", "GSTATE_DYN", StartedAt.AddSeconds(1)));
        capture.Append(await ObserveAsync("RACE1", "GSTATE_DYN", StartedAt.AddSeconds(2)));
        var menuAt = StartedAt.AddSeconds(3);
        capture.Append(await ObserveAsync("RACE1", "GSTATE_SETUP", menuAt));

        var proof = capture.BuildProof(Context());
        Assert.Equal(QToRaceLifecycleState.Unknown, proof.State);
        Assert.Null(proof.RaceObservation);
    }

    [Fact]
    public async Task Unmapped_observation_after_race_still_blocks_proof()
    {
        await using var capture = NewCapture();
        capture.Append(await ObserveAsync("QUALIFY1", "GSTATE_DYN", StartedAt.AddSeconds(1)));
        capture.Append(await ObserveAsync("RACE1", "GSTATE_DYN", StartedAt.AddSeconds(2)));
        capture.Append(await ObserveAsync("unmapped", "GSTATE_SETUP", StartedAt.AddSeconds(3)));

        Assert.Equal(QToRaceLifecycleState.Unknown, capture.BuildProof(Context()).State);
    }

    private static readonly DateTimeOffset StartedAt = new(2026, 10, 28, 11, 0, 0, TimeSpan.Zero);

    // Test-local candidate mapping only; no reviewed production profile is installed.
    private static readonly Dictionary<string, LmuSessionPhase> Tokens = new(StringComparer.Ordinal)
    {
        ["QUALIFY1"] = LmuSessionPhase.Qualifying,
        ["RACE1"] = LmuSessionPhase.Race
    };

    private static QToRaceLifecycleContext Context() => new(new CareerId("offline-career"),
        new AttemptId("offline-attempt"), new SessionId("q"), new SessionId("r"),
        "offline-run", "offline-fingerprint", StartedAt);

    private static LmuLifecycleCapture NewCapture() => new(new UnsupportedSessionLifecycleObserver());

    private static async Task<LmuSessionLifecycleObservation> ObserveAsync(
        string token, string gameState, DateTimeOffset at)
    {
        var body = JsonSerializer.Serialize(new
        {
            state = new { gameSession = token, gameState },
            loadingStatus = new { loading = false }
        });
        var handler = new Handler(body);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://offline.invalid") };
        var observer = new NavigationStateSessionLifecycleObserver(new LmuRestClient(http), Tokens, () => at);
        var observation = await observer.ObserveAsync(default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(LmuLifecycleDigest.Of(body), observation.RawDigest);
        Assert.Equal(NavigationStateSessionLifecycleObserver.SourceId, observation.Source);
        return observation;
    }

    private sealed class Handler(string body) : HttpMessageHandler
    {
        internal int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/navigation/state", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
