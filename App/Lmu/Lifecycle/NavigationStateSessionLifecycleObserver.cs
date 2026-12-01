using System.Collections.Immutable;
using System.Text.Json;

namespace LMUPowerPack.Lmu.Lifecycle;

/// <summary>GET-only discriminator. Tokens are exact reviewed machine input, never heuristics.</summary>
public sealed class NavigationStateSessionLifecycleObserver : ILmuSessionLifecycleObserver
{
    public const string SourceId = "lmu-navigation-state-v1";
    public const string Endpoint = "/navigation/state";
    private readonly LmuRestClient _rest;
    private readonly ImmutableDictionary<string, LmuSessionPhase> _tokens;
    private readonly Func<DateTimeOffset> _clock;

    public NavigationStateSessionLifecycleObserver(LmuRestClient rest,
        IReadOnlyDictionary<string, LmuSessionPhase> tokens, Func<DateTimeOffset>? clock = null)
    {
        _rest = rest;
        _tokens = tokens.ToImmutableDictionary(StringComparer.Ordinal);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<LmuSessionLifecycleObservation> ObserveAsync(CancellationToken ct)
    {
        var response = await _rest.GetAsync(Endpoint, ct).ConfigureAwait(false);
        var digest = LmuLifecycleDigest.Of(response.Body);
        LmuSessionLifecycleObservation Unknown(string reason, string? token = null) =>
            new(LmuSessionPhase.Unknown, token, _clock(), SourceId, digest, reason);
        if (!response.IsSuccess || response.TransportError is not null)
            return Unknown("NavigationStateUnreachable");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            // Duplicate property names are ambiguous, even if their values happen to agree.
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Count(p => p.Name == "state") != 1
                || !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object
                || state.EnumerateObject().Count(p => p.Name == "gameSession") != 1
                || !state.TryGetProperty("gameSession", out var session) || session.ValueKind != JsonValueKind.String)
                return Unknown("SessionTokenMissingOrAmbiguous");
            var token = session.GetString();
            if (string.IsNullOrWhiteSpace(token)) return Unknown("SessionTokenMissing");
            if (!_tokens.TryGetValue(token, out var phase)
                || phase is not (LmuSessionPhase.Qualifying or LmuSessionPhase.Race))
                return Unknown("SessionTokenUnmapped", token);
            // LMU retains gameSession after returning to setup/menu. A mapped token
            // alone is not an active phase. Missing/ambiguous activity data fails closed.
            if (state.EnumerateObject().Count(p => p.Name == "gameState") != 1
                || !state.TryGetProperty("gameState", out var gameState)
                || gameState.ValueKind != JsonValueKind.String
                || !string.Equals(gameState.GetString(), "GSTATE_DYN", StringComparison.Ordinal))
                return Unknown("SessionNotVerifiedActive", token);
            if (root.EnumerateObject().Count(p => p.Name == "loadingStatus") != 1
                || !root.TryGetProperty("loadingStatus", out var loadingStatus)
                || loadingStatus.ValueKind != JsonValueKind.Object
                || loadingStatus.EnumerateObject().Count(p => p.Name == "loading") != 1
                || !loadingStatus.TryGetProperty("loading", out var loading)
                || loading.ValueKind != JsonValueKind.False)
                return Unknown("SessionLoadingOrUnverified", token);
            return new(phase, token, _clock(), SourceId, digest);
        }
        catch (JsonException) { return Unknown("NavigationStateInvalidJson"); }
    }
}
