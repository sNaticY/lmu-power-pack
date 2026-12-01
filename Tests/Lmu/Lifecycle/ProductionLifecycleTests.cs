using System.Net;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Lifecycle;
using Xunit;

namespace LMUPowerPack.Tests.Lmu.Lifecycle;

public sealed class ProductionLifecycleTests
{
    [Theory]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-q\",\"gameState\":\"GSTATE_DYN\"},\"loadingStatus\":{\"loading\":false}}", 200, LmuSessionPhase.Qualifying)]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-r\",\"gameState\":\"GSTATE_DYN\"},\"loadingStatus\":{\"loading\":false}}", 200, LmuSessionPhase.Race)]
    [InlineData("{\"state\":{\"gameSession\":\"REVIEWED-Q\"}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":\"QUALIFY1\"}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":\" reviewed-q\"}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":42}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-q\",\"gameSession\":\"reviewed-r\"}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-q\"},\"state\":{\"gameSession\":\"reviewed-r\"}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{}}", 200, LmuSessionPhase.Unknown)]
    [InlineData("[]", 200, LmuSessionPhase.Unknown)]
    [InlineData("invalid", 200, LmuSessionPhase.Unknown)]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-q\"}}", 503, LmuSessionPhase.Unknown)]
    public async Task Exact_tokens_only_and_one_GET(string body, int status, LmuSessionPhase expected)
    {
        var handler = new Handler(body, status);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://offline.invalid") };
        var observer = new NavigationStateSessionLifecycleObserver(new LmuRestClient(http), Tokens);
        var observation = await observer.ObserveAsync(default);
        Assert.Equal(expected, observation.Phase);
        Assert.Equal(NavigationStateSessionLifecycleObserver.SourceId, observation.Source);
        Assert.Equal(LmuLifecycleDigest.Of(body), observation.RawDigest);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("", "{\"loading\":false}")]
    [InlineData(",\"gameState\":null", "{\"loading\":false}")]
    [InlineData(",\"gameState\":42", "{\"loading\":false}")]
    [InlineData(",\"gameState\":\"gstate_dyn\"", "{\"loading\":false}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN \"", "{\"loading\":false}")]
    [InlineData(",\"gameState\":\"unknown\"", "{\"loading\":false}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":false}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "null")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "[]")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":null}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":true}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":\"false\"}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":0}")]
    [InlineData(",\"gameState\":\"GSTATE_DYN\"", "{\"loading\":false,\"loading\":false}")]
    public async Task Missing_ambiguous_or_inactive_activity_is_unknown(string gameStateProperty, string loadingStatus)
    {
        var body = "{\"state\":{\"gameSession\":\"reviewed-r\"" + gameStateProperty
            + "},\"loadingStatus\":" + loadingStatus + "}";
        await AssertUnknownActivityAsync(body);
    }

    [Theory]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-r\",\"gameState\":\"GSTATE_DYN\"}}")]
    [InlineData("{\"state\":{\"gameSession\":\"reviewed-r\",\"gameState\":\"GSTATE_DYN\"},\"loadingStatus\":{\"loading\":false},\"loadingStatus\":{\"loading\":false}}")]
    public Task Missing_or_duplicate_loading_status_is_unknown(string body) => AssertUnknownActivityAsync(body);

    private static async Task AssertUnknownActivityAsync(string body)
    {
        var handler = new Handler(body, 200);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://offline.invalid") };
        var observer = new NavigationStateSessionLifecycleObserver(new LmuRestClient(http), Tokens);
        var observation = await observer.ObserveAsync(default);
        Assert.Equal(LmuSessionPhase.Unknown, observation.Phase);
        Assert.Equal("reviewed-r", observation.SessionToken);
        Assert.False(string.IsNullOrWhiteSpace(observation.UnknownReason));
        Assert.Equal(LmuLifecycleDigest.Of(body), observation.RawDigest);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Transport_failure_is_unknown_and_cancellation_propagates()
    {
        using var http = new HttpClient(new Handler("", 0)) { BaseAddress = new Uri("http://offline.invalid") };
        var observer = new NavigationStateSessionLifecycleObserver(new LmuRestClient(http), Tokens);
        Assert.Equal(LmuSessionPhase.Unknown, (await observer.ObserveAsync(default)).Phase);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observer.ObserveAsync(stop.Token));
    }

    [Theory]
    [InlineData(false, false, QToRaceLifecycleState.Observed)]
    [InlineData(true, false, QToRaceLifecycleState.Unknown)]
    [InlineData(false, true, QToRaceLifecycleState.Unknown)]
    public async Task Pre_session_noise_ignored_but_gap_and_overflow_never_discarded(bool gap, bool overflow,
        QToRaceLifecycleState expected)
    {
        var context = Context();
        await using var capture = new LmuLifecycleCapture(new UnsupportedSessionLifecycleObserver(), capacity: 2);
        capture.Append(Observation(LmuSessionPhase.Unknown, context.ExecutionStartedAtUtc));
        capture.Append(Observation(LmuSessionPhase.Qualifying, context.ExecutionStartedAtUtc.AddSeconds(1)));
        if (gap) capture.Append(Observation(LmuSessionPhase.Unknown, context.ExecutionStartedAtUtc.AddSeconds(2)));
        capture.Append(Observation(LmuSessionPhase.Race, context.ExecutionStartedAtUtc.AddSeconds(3)));
        if (overflow) capture.Append(Observation(LmuSessionPhase.Race, context.ExecutionStartedAtUtc.AddSeconds(4)));
        Assert.Equal(expected, capture.BuildProof(context).State);
    }

    [Theory]
    [InlineData(LmuSessionPhase.Qualifying)]
    [InlineData(LmuSessionPhase.Race)]
    public async Task One_phase_and_restart_cannot_prove_transition(LmuSessionPhase phase)
    {
        var context = Context();
        await using var capture = new LmuLifecycleCapture(new UnsupportedSessionLifecycleObserver());
        capture.Append(Observation(phase, context.ExecutionStartedAtUtc.AddSeconds(1)));
        Assert.NotEqual(QToRaceLifecycleState.Observed, capture.BuildProof(context).State);
        await using var restarted = new LmuLifecycleCapture(new UnsupportedSessionLifecycleObserver());
        Assert.Equal(QToRaceLifecycleState.Unknown, restarted.BuildProof(context).State);
    }

    [Fact]
    public async Task Stop_and_dispose_cancel_inflight_observation_and_single_use()
    {
        var observer = new WaitingObserver();
        var capture = new LmuLifecycleCapture(observer);
        capture.Start();
        await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidOperationException>(() => capture.Start());
        await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observer.Cancelled);
        await capture.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => capture.Start());
    }

    private static readonly Dictionary<string, LmuSessionPhase> Tokens = new(StringComparer.Ordinal)
    { ["reviewed-q"] = LmuSessionPhase.Qualifying, ["reviewed-r"] = LmuSessionPhase.Race };
    private static QToRaceLifecycleContext Context() => new(new CareerId("career"), new AttemptId("attempt"),
        new SessionId("q"), new SessionId("r"), "run", "fingerprint", DateTimeOffset.UtcNow);
    private static LmuSessionLifecycleObservation Observation(LmuSessionPhase phase, DateTimeOffset at) =>
        new(phase, phase.ToString(), at, "offline-observer", LmuLifecycleDigest.Of(phase.ToString()));

    private sealed class Handler(string body, int status) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/navigation/state", request.RequestUri!.AbsolutePath);
            if (status == 0) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }
    private sealed class WaitingObserver : ILmuSessionLifecycleObserver
    {
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        public async Task<LmuSessionLifecycleObservation> ObserveAsync(CancellationToken ct)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            throw new InvalidOperationException();
        }
    }
}
