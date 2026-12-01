using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu.Availability;

/// <summary>
/// Verbatim response from a read-only LMU endpoint. Non-2xx and transport failures are returned,
/// never converted into ownership facts.
/// </summary>
public sealed record LmuReadOnlyResponse(int StatusCode, string Body, string? TransportError = null)
{
    public bool Reached => TransportError is null;
    public bool IsSuccess => Reached && StatusCode is >= 200 and < 300;
}

/// <summary>
/// Injectable read-only HTTP seam. It intentionally exposes no general POST/PUT/DELETE surface:
/// <see cref="PostReadOnlyAsync"/> is only for the documented LMU read-back endpoints that use POST
/// without changing game state (current season and season-scoped available vehicles).
/// </summary>
public interface ILmuReadOnlyHttp
{
    Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct);

    Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? jsonBody, CancellationToken ct);
}

/// <summary>
/// Adapter over the existing LMU REST client. No write endpoint is exposed through this seam and no
/// season switch is performed; the availability service only uses the three documented read-back
/// endpoints.
/// </summary>
public sealed class LmuReadOnlyRest(LmuRestClient rest) : ILmuReadOnlyHttp
{
    private readonly LmuRestClient _rest = rest ?? throw new ArgumentNullException(nameof(rest));

    public async Task<LmuReadOnlyResponse> GetAsync(string path, CancellationToken ct)
    {
        var response = await _rest.GetAsync(path, ct).ConfigureAwait(false);
        return new LmuReadOnlyResponse(response.StatusCode, response.Body, response.TransportError);
    }

    public async Task<LmuReadOnlyResponse> PostReadOnlyAsync(string path, string? jsonBody, CancellationToken ct)
    {
        JsonNode? payload = string.IsNullOrWhiteSpace(jsonBody) ? null : JsonNode.Parse(jsonBody);
        var response = await _rest.PostJsonAsync(path, payload, ct).ConfigureAwait(false);
        return new LmuReadOnlyResponse(response.StatusCode, response.Body, response.TransportError);
    }
}
