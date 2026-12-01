using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu.Availability;

/// <summary>
/// The exact season-scoped read-back endpoints used for automatic availability. None of these
/// switches season or writes game state; the two POST-shaped reads are LMU read-backs only.
/// </summary>
public static class LmuAvailabilityEndpoints
{
    public const string CurrentSeason = "/rest/sessions/Championship/getCurrentChampTemplate";
    public const string TracksInSeries = "/rest/sessions/getTracksInSeries";
    public const string AvailableVehicles = "/rest/sessions/getAllAvailableVehicles";
    public const string ActiveSeasonSelectorJson = "\"ActiveChampTemplate\"";
}

/// <summary>
/// Fail-closed LIVE LMU availability verifier. It never reads global settings, never switches
/// season, never fuzzy-matches names, never caches a proof and never accepts a caller-owned bool.
/// It is not a Steam/DLC entitlement check; a verified snapshot only says LMU reported the exact
/// season/track/car as usable at that instant.
/// </summary>
public sealed class LmuAvailabilityService : ILmuAvailabilityVerifier
{
    private readonly ILmuReadOnlyHttp _http;
    private readonly Func<DateTimeOffset> _utcNow;

    public LmuAvailabilityService(ILmuReadOnlyHttp http, Func<DateTimeOffset>? utcNow = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public Task<LmuAvailabilitySnapshot> VerifyEnrollmentAsync(
        LmuAvailabilityRequest request, CancellationToken ct = default) =>
        VerifyCoreAsync(request, LmuAvailabilityPurpose.Enrollment, ct);

    public Task<LmuAvailabilitySnapshot> VerifyPreDispatchAsync(
        LmuAvailabilityRequest request, CancellationToken ct = default) =>
        VerifyCoreAsync(request, LmuAvailabilityPurpose.PreDispatchRecheck, ct);

    private async Task<LmuAvailabilitySnapshot> VerifyCoreAsync(
        LmuAvailabilityRequest request, LmuAvailabilityPurpose purpose, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var capturedAt = _utcNow();
        var issues = new List<LmuAvailabilityIssue>();
        var components = new List<LmuAvailabilityComponentProof>();
        var reads = new List<LmuAvailabilityReadEvidence>();

        if (!ValidRequest(request))
        {
            AddIssue(issues, "InvalidRequest",
                "An exact non-blank season, track, car and a non-empty RequestId are required.");
            foreach (var component in AllComponents)
                AddStoppedComponent(components, issues, request, component, LmuAvailabilityState.Missing);
            return Snapshot(request, purpose, capturedAt, components, reads, issues);
        }

        if (ct.IsCancellationRequested)
        {
            AddIssue(issues, "Cancelled", "Availability verification was cancelled before any read.");
            foreach (var component in AllComponents)
                AddStoppedComponent(components, issues, request, component, LmuAvailabilityState.Cancelled);
            return Snapshot(request, purpose, capturedAt, components, reads, issues);
        }

        var firstSeason = await ReadSeasonAsync(request, LmuAvailabilityReadRoles.SeasonBeforeTracks,
            ct, reads, issues).ConfigureAwait(false);
        components.Add(firstSeason);
        if (firstSeason.State != LmuAvailabilityState.Verified)
        {
            AddStoppedComponent(components, issues, request, LmuAvailabilityComponent.Track, LmuAvailabilityState.NotEvaluated);
            AddStoppedComponent(components, issues, request, LmuAvailabilityComponent.Car, LmuAvailabilityState.NotEvaluated);
            return Snapshot(request, purpose, capturedAt, components, reads, issues);
        }

        var trackOutcome = await ReadAsync(
            LmuAvailabilityEndpoints.TracksInSeries, postRead: false, body: null, ct).ConfigureAwait(false);
        reads.Add(ReadEvidence(reads.Count, LmuAvailabilityReadRoles.Tracks,
            LmuAvailabilityEndpoints.TracksInSeries, trackOutcome));
        components.Add(trackOutcome.Failure is { }
            ? FailureProof(LmuAvailabilityComponent.Track, request.TrackAssetId, trackOutcome, issues)
            : EvaluateAsset(trackOutcome.Response!, LmuAvailabilityComponent.Track, request.TrackAssetId, issues));
        if (trackOutcome.Failure == LmuAvailabilityState.Cancelled)
        {
            AddStoppedComponent(components, issues, request, LmuAvailabilityComponent.Car, LmuAvailabilityState.NotEvaluated);
            return Snapshot(request, purpose, capturedAt, components, reads, issues);
        }

        var secondSeason = await ReadSeasonAsync(request, LmuAvailabilityReadRoles.SeasonBeforeVehicles,
            ct, reads, issues).ConfigureAwait(false);
        components[0] = secondSeason;
        if (secondSeason.State != LmuAvailabilityState.Verified)
        {
            AddStoppedComponent(components, issues, request, LmuAvailabilityComponent.Car, LmuAvailabilityState.NotEvaluated);
            return Snapshot(request, purpose, capturedAt, components, reads, issues);
        }

        var carOutcome = await ReadAsync(
            LmuAvailabilityEndpoints.AvailableVehicles,
            postRead: true,
            body: LmuAvailabilityEndpoints.ActiveSeasonSelectorJson, ct).ConfigureAwait(false);
        reads.Add(ReadEvidence(reads.Count, LmuAvailabilityReadRoles.Vehicles,
            LmuAvailabilityEndpoints.AvailableVehicles, carOutcome));
        components.Add(carOutcome.Failure is { }
            ? FailureProof(LmuAvailabilityComponent.Car, request.CarAssetId, carOutcome, issues)
            : EvaluateAsset(carOutcome.Response!, LmuAvailabilityComponent.Car, request.CarAssetId, issues, request.ExpectedCarClass));
        if (carOutcome.Failure == LmuAvailabilityState.Cancelled)
            return Snapshot(request, purpose, capturedAt, components, reads, issues);

        var thirdSeason = await ReadSeasonAsync(request, LmuAvailabilityReadRoles.SeasonAfterVehicles,
            ct, reads, issues).ConfigureAwait(false);
        components[0] = thirdSeason;
        var snapshot = Snapshot(request, purpose, capturedAt, components, reads, issues);
        if (snapshot.IsVerified && request.ExpectedCarClass is not null)
        {
            var entry = ParseArray(carOutcome.Response!.Body)!.OfType<JsonObject>()
                .Single(node => string.Equals(ReadId(node), request.CarAssetId, StringComparison.OrdinalIgnoreCase));
            snapshot.WithVehicle(LmuAssets.ParseVehicles(new JsonArray(entry.DeepClone())).SingleOrDefault());
        }
        return snapshot;
    }

    private async Task<LmuAvailabilityComponentProof> ReadSeasonAsync(
        LmuAvailabilityRequest request, string role, CancellationToken ct,
        List<LmuAvailabilityReadEvidence> reads, List<LmuAvailabilityIssue> issues)
    {
        var outcome = await ReadAsync(
            LmuAvailabilityEndpoints.CurrentSeason, postRead: true, body: null, ct).ConfigureAwait(false);
        reads.Add(ReadEvidence(reads.Count, role, LmuAvailabilityEndpoints.CurrentSeason, outcome));

        if (outcome.Failure is { })
            return FailureProof(LmuAvailabilityComponent.Season, request.SeasonId, outcome, issues);
        if (outcome.Response is not { } response)
            return Proof(LmuAvailabilityComponent.Season, request.SeasonId, null, null,
                LmuAvailabilityState.RequestFailed, null, issues,
                new LmuAvailabilityIssue("RequestFailed", "The current-season read produced no response."));
        return EvaluateSeason(response, request.SeasonId, issues);
    }

    private static LmuAvailabilityComponentProof EvaluateSeason(
        LmuReadOnlyResponse response, string expected, List<LmuAvailabilityIssue> issues)
    {
        var digest = Digest(response.Body);
        if (!response.IsSuccess)
            return FailureProof(LmuAvailabilityComponent.Season, expected, response, digest, issues);

        var actual = ParseSeason(response.Body);
        if (actual is null)
            return Proof(LmuAvailabilityComponent.Season, expected, null, null,
                LmuAvailabilityState.Malformed, digest, issues,
                new LmuAvailabilityIssue("MalformedSeason", $"Current season body '{response.Body}' is not a readable season."));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            return Proof(LmuAvailabilityComponent.Season, expected, actual, null,
                LmuAvailabilityState.Mismatch, digest, issues,
                new LmuAvailabilityIssue("SeasonMismatch", $"LMU reports current season '{actual}', requested '{expected}'."));
        return Proof(LmuAvailabilityComponent.Season, expected, actual, null,
            LmuAvailabilityState.Verified, digest, issues);
    }

    private static LmuAvailabilityComponentProof EvaluateAsset(
        LmuReadOnlyResponse response, LmuAvailabilityComponent component, string requestedId,
        List<LmuAvailabilityIssue> issues, string? expectedCarClass = null)
    {
        var digest = Digest(response.Body);
        if (!response.IsSuccess)
            return FailureProof(component, requestedId, response, digest, issues);

        if (ArrayShapeError(response.Body) is { } shapeError)
            return Proof(component, requestedId, null, null, LmuAvailabilityState.Malformed, digest, issues,
                new LmuAvailabilityIssue(shapeError,
                    $"{component} response is not an array of unique-property objects."));

        var array = ParseArray(response.Body);
        if (array is null)
            return Proof(component, requestedId, null, null, LmuAvailabilityState.Malformed, digest, issues,
                new LmuAvailabilityIssue("MalformedJson", $"{component} response is not a JSON array."));

        var entries = array.OfType<JsonObject>()
            .Select(entry => (Entry: entry, Id: ReadId(entry)))
            .ToArray();
        var duplicate = entries
            .Where(entry => entry.Id is not null)
            .GroupBy(entry => entry.Id!, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            return Proof(component, requestedId, requestedId, null, LmuAvailabilityState.Ambiguous, digest, issues,
                new LmuAvailabilityIssue("DuplicateAssetId",
                    $"{component} response repeats id '{duplicate.Key}', so exact ownership is ambiguous."));

        var matches = entries
            .Where(entry => entry.Id is not null
                && string.Equals(entry.Id, requestedId, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Entry)
            .ToList();

        if (matches.Count == 0)
            return Proof(component, requestedId, null, null, LmuAvailabilityState.Missing, digest, issues,
                new LmuAvailabilityIssue("AssetMissing", $"Exact {component} id '{requestedId}' is absent."));
        if (matches.Count > 1)
            return Proof(component, requestedId, requestedId, null, LmuAvailabilityState.Ambiguous, digest, issues,
                new LmuAvailabilityIssue("DuplicateAssetId", $"More than one {component} entry has exact id '{requestedId}'."));

        if (expectedCarClass is not null)
        {
            var path = matches[0]["fullPathTree"] is JsonValue pathValue && pathValue.TryGetValue<string>(out var text) ? text : "";
            var classes = path.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (classes.Length < 3 || !classes.Skip(1).SkipLast(1).Any(value =>
                string.Equals(value, expectedCarClass, StringComparison.OrdinalIgnoreCase)
                || (expectedCarClass == "GT3" && string.Equals(value, "LMGT3", StringComparison.OrdinalIgnoreCase))))
                return Proof(component, requestedId, requestedId, null, LmuAvailabilityState.Mismatch, digest, issues,
                    new LmuAvailabilityIssue("CarClassMismatch", $"Exact car '{requestedId}' is not in the event's {expectedCarClass} class."));
        }

        var owned = ReadOwned(matches[0], out var ownedError);
        if (ownedError is not null)
            return Proof(component, requestedId, requestedId, null, LmuAvailabilityState.Malformed, digest, issues,
                new LmuAvailabilityIssue(ownedError,
                    $"Exact {component} id '{requestedId}' has no unambiguous explicit owned flag."));
        if (owned == false)
            return Proof(component, requestedId, requestedId, false, LmuAvailabilityState.NotOwned, digest, issues,
                new LmuAvailabilityIssue("AssetNotOwned", $"LMU explicitly reports exact {component} id '{requestedId}' as not owned."));
        return Proof(component, requestedId, requestedId, true, LmuAvailabilityState.Verified, digest, issues);
    }

    private static LmuAvailabilityComponentProof FailureProof(
        LmuAvailabilityComponent component, string requestedId, ReadOutcome outcome,
        List<LmuAvailabilityIssue> issues) =>
        FailureProof(component, requestedId, outcome.Response, Digest(outcome.Response?.Body), issues,
            outcome.Issue ?? new LmuAvailabilityIssue("RequestFailed", $"{component} read failed."));

    private static LmuAvailabilityComponentProof FailureProof(
        LmuAvailabilityComponent component, string requestedId, LmuReadOnlyResponse response,
        string? digest, List<LmuAvailabilityIssue> issues) =>
        FailureProof(component, requestedId, response, digest, issues,
            new LmuAvailabilityIssue("NonSuccessStatus",
                $"{component} read returned HTTP {response.StatusCode}{(response.TransportError is null ? "" : " / " + response.TransportError)}."));

    private static LmuAvailabilityComponentProof FailureProof(
        LmuAvailabilityComponent component, string requestedId, LmuReadOnlyResponse? response,
        string? digest, List<LmuAvailabilityIssue> issues, LmuAvailabilityIssue issue)
    {
        AddIssue(issues, issue);
        var state = issue.Code == "Cancelled"
            ? LmuAvailabilityState.Cancelled
            : LmuAvailabilityState.RequestFailed;
        return new LmuAvailabilityComponentProof(component, requestedId, null, null, state, digest,
            [issue]);
    }

    private static LmuAvailabilityComponentProof Proof(
        LmuAvailabilityComponent component, string requestedId, string? matchedId, bool? reportedOwned,
        LmuAvailabilityState state, string? digest, List<LmuAvailabilityIssue> issues,
        params LmuAvailabilityIssue[] localIssues)
    {
        foreach (var issue in localIssues)
            AddIssue(issues, issue);
        return new LmuAvailabilityComponentProof(component, requestedId, matchedId, reportedOwned, state,
            digest, [.. localIssues]);
    }

    private static void AddStoppedComponent(
        List<LmuAvailabilityComponentProof> components, List<LmuAvailabilityIssue> issues,
        LmuAvailabilityRequest request, LmuAvailabilityComponent component, LmuAvailabilityState state)
    {
        var issue = new LmuAvailabilityIssue(
            state == LmuAvailabilityState.Cancelled ? "Cancelled" : state == LmuAvailabilityState.Missing ? "InvalidRequest" : "NotEvaluated",
            state == LmuAvailabilityState.Cancelled
                ? $"{component} was not read because verification was cancelled."
                : state == LmuAvailabilityState.Missing
                    ? $"{component} was not read because the request was invalid."
                    : $"{component} was not read because an earlier exact check failed.");
        AddIssue(issues, issue);
        components.Add(new LmuAvailabilityComponentProof(component, RequestedId(request, component),
            null, null, state, null, [issue]));
    }

    private async Task<ReadOutcome> ReadAsync(
        string path, bool postRead, string? body, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new ReadOutcome(null, LmuAvailabilityState.Cancelled,
                new LmuAvailabilityIssue("Cancelled", $"Read '{path}' was cancelled."));
        try
        {
            var response = postRead
                ? await _http.PostReadOnlyAsync(path, body, ct).ConfigureAwait(false)
                : await _http.GetAsync(path, ct).ConfigureAwait(false);
            return new ReadOutcome(response, null, null);
        }
        catch (OperationCanceledException)
        {
            return new ReadOutcome(null, LmuAvailabilityState.Cancelled,
                new LmuAvailabilityIssue("Cancelled", $"Read '{path}' was cancelled."));
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException or IOException)
        {
            return new ReadOutcome(null, LmuAvailabilityState.RequestFailed,
                new LmuAvailabilityIssue("HttpFailure", $"Read '{path}' failed: {exception.Message}"));
        }
    }

    private static bool ValidRequest(LmuAvailabilityRequest request) =>
        request.RequestId != Guid.Empty
        && !string.IsNullOrWhiteSpace(request.SeasonId)
        && !string.IsNullOrWhiteSpace(request.TrackAssetId)
        && !string.IsNullOrWhiteSpace(request.CarAssetId);

    private static string? ParseSeason(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var node = JsonNode.Parse(body);
            if (node is JsonValue value && value.TryGetValue<string>(out var text)) return NullIfBlank(text);
            if (node is not null) return null;
        }
        catch (JsonException)
        {
            // LMU has answered this endpoint with a bare unquoted string. Fall through to that form.
        }
        var raw = body.Trim();
        if (raw.Contains('"')) return null;
        return raw is "null" or "" || raw.IndexOfAny(['{', '}', '[', ']']) >= 0 ? null : raw;
    }

    private static JsonArray? ParseArray(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonNode.Parse(body) as JsonArray; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Strict shape check over the raw document: an array, every element an object, and no repeated
    /// property name inside one object. Duplicate JSON properties are ambiguous, not last-wins.
    /// </summary>
    private static string? ArrayShapeError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "MalformedJson";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return "MalformedJson";
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) return "MalformedArrayElement";
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                    if (!names.Add(property.Name)) return "DuplicateProperty";
            }
            return null;
        }
        catch (JsonException)
        {
            return "MalformedJson";
        }
    }

    private static string? ReadId(JsonObject node) =>
        node.TryGetPropertyValue("id", out var idNode)
        && idNode is JsonValue value
        && value.TryGetValue<string>(out var id)
        && NullIfBlank(id) is { } normalized
            ? normalized
            : null;

    /// <summary>
    /// Accepts explicit <c>owned</c> or <c>isOwned</c> only as a JSON boolean. Missing, non-boolean
    /// or conflicting values are not ownership. No string/number coercion is allowed.
    /// </summary>
    private static bool? ReadOwned(JsonObject node, out string? error)
    {
        error = null;
        var hasIsOwned = node.TryGetPropertyValue("isOwned", out var isOwnedNode);
        var hasOwned = node.TryGetPropertyValue("owned", out var ownedNode);
        bool? isOwned = null;
        bool? owned = null;

        if (hasIsOwned)
        {
            if (!TryBool(isOwnedNode, out var value))
            {
                error = "MalformedOwnedFlag";
                return null;
            }
            isOwned = value;
        }
        if (hasOwned)
        {
            if (!TryBool(ownedNode, out var value))
            {
                error = "MalformedOwnedFlag";
                return null;
            }
            owned = value;
        }
        if (hasIsOwned && hasOwned && isOwned != owned)
        {
            error = "ConflictingOwnedFlags";
            return null;
        }
        if (!hasIsOwned && !hasOwned)
        {
            error = "MissingOwnedFlag";
            return null;
        }
        return hasIsOwned ? isOwned : owned;
    }

    private static bool TryBool(JsonNode? node, out bool value)
    {
        value = false;
        return node is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out value);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Digest(string? body) =>
        body is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private static LmuAvailabilityReadEvidence ReadEvidence(
        int sequence, string role, string path, ReadOutcome outcome)
    {
        var response = outcome.Response;
        return new LmuAvailabilityReadEvidence(
            sequence,
            role,
            path,
            response?.StatusCode ?? 0,
            response?.Reached == true,
            response is null ? null : Digest(response.Body));
    }

    private static string RequestedId(LmuAvailabilityRequest request, LmuAvailabilityComponent component) =>
        component switch
        {
            LmuAvailabilityComponent.Season => request.SeasonId,
            LmuAvailabilityComponent.Track => request.TrackAssetId,
            LmuAvailabilityComponent.Car => request.CarAssetId,
            _ => string.Empty
        };

    private static void AddIssue(List<LmuAvailabilityIssue> issues, LmuAvailabilityIssue issue)
    {
        if (!issues.Contains(issue)) issues.Add(issue);
    }

    private static void AddIssue(List<LmuAvailabilityIssue> issues, string code, string detail) =>
        AddIssue(issues, new LmuAvailabilityIssue(code, detail));

    private static LmuAvailabilitySnapshot Snapshot(
        LmuAvailabilityRequest request, LmuAvailabilityPurpose purpose, DateTimeOffset capturedAt,
        List<LmuAvailabilityComponentProof> components, List<LmuAvailabilityReadEvidence> reads,
        List<LmuAvailabilityIssue> issues) =>
        LmuAvailabilitySnapshot.Create(request, purpose, capturedAt,
            components.ToImmutableArray(), reads.ToImmutableArray(), issues.ToImmutableArray());

    private static readonly LmuAvailabilityComponent[] AllComponents =
        [LmuAvailabilityComponent.Season, LmuAvailabilityComponent.Track, LmuAvailabilityComponent.Car];

    private sealed record ReadOutcome(
        LmuReadOnlyResponse? Response, LmuAvailabilityState? Failure, LmuAvailabilityIssue? Issue);
}
