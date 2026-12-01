// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuRestClient.cs
// Namespace AceCareer.Adapters.Racing.Lmu -> LMUPowerPack.Lmu. No licence file in source; reuse authorised.

using System.Text;
using System.Text.Json.Nodes;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Raw access to LMU's built-in local REST API (default <c>http://localhost:6397</c>), the same
/// one the game's own menu UI drives.
/// <para>
/// Non-2xx responses are returned rather than thrown, because several of them are load-bearing
/// signals rather than errors: <c>GetGameState</c> answers 503 with a JSON body whenever the
/// game sits outside an active session, and the preset endpoints answer 400 during the few
/// minutes of post-race cooldown.
/// </para>
/// </summary>
public sealed class LmuRestClient
{
    public const string DefaultBaseAddress = "http://localhost:6397";

    private readonly HttpClient _http;

    public LmuRestClient(HttpClient http) => _http = http;

    public static LmuRestClient CreateDefault() =>
        new(new HttpClient { BaseAddress = new Uri(DefaultBaseAddress), Timeout = TimeSpan.FromSeconds(30) });

    /// <param name="StatusCode">0 when the request never reached the game at all.</param>
    /// <param name="Body">Raw response text, kept verbatim for the debug page.</param>
    public sealed record Response(int StatusCode, string Body, string? TransportError = null)
    {
        public bool IsSuccess => StatusCode is >= 200 and < 300;

        /// <summary>
        /// Whether the game answered at all. A 503 from <c>GetGameState</c> still proves the game
        /// is running — only a transport failure means it is not.
        /// </summary>
        public bool Reached => TransportError is null;

        /// <summary>Null when the body is empty or not JSON; several endpoints answer with bare text.</summary>
        public JsonNode? Json()
        {
            if (string.IsNullOrWhiteSpace(Body)) return null;
            try { return JsonNode.Parse(Body); }
            catch (System.Text.Json.JsonException) { return null; }
        }
    }

    public Task<Response> GetAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);

    /// <summary>The official SaveLoad list call sends POST with no JSON payload.</summary>
    public Task<Response> PostEmptyAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, path), cancellationToken);

    /// <summary>
    /// A null payload sends an <em>empty</em> body that still carries the JSON content type —
    /// not <c>{}</c>, not the literal <c>null</c>, and not "no content at all".
    /// <para>
    /// All four forms are distinguishable and only this one works. Measured against a live game,
    /// <c>requestPreset</c> answers:
    /// </para>
    /// <list type="bullet">
    /// <item>no <c>Content-Type</c> header → <b>HTTP 400</b>, whatever the body;</item>
    /// <item>empty body → the 68-key session preset, which is the one thing we want;</item>
    /// <item>the literal <c>null</c> → HTTP 200 and a 47 kB dump of the <em>whole player profile</em>,
    /// which is not a session preset and must never be fed back to <c>applyPreset</c>;</item>
    /// <item><c>{}</c> → HTTP 200 whose body is the bare literal <c>null</c> — the state that killed
    /// the game process.</item>
    /// </list>
    /// <para>
    /// The game gates on the content-type header — not the body — so the empty body must still
    /// carry <c>application/json</c>.
    /// </para>
    /// </summary>
    public Task<Response> PostJsonAsync(string path, JsonNode? payload, CancellationToken cancellationToken) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(payload?.ToJsonString() ?? string.Empty, Encoding.UTF8, "application/json"),
        }, cancellationToken);

    /// <summary>
    /// Posts a bare, unquoted string body. The endpoints are not consistent about this —
    /// <c>/rest/race/track</c> wants the raw track id as the whole body while
    /// <c>SetCurrentVehicle</c> wants a JSON object — so both forms have to exist.
    /// </summary>
    public Task<Response> PostRawAsync(string path, string body, CancellationToken cancellationToken) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        }, cancellationToken);

    public Task<Response> DeleteAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, path), cancellationToken);

    private async Task<Response> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new Response((int)response.StatusCode, body);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            // Status 0, never 503: a real 503 means the game answered, and conflating the two
            // would break the "did we reach the game at all" test that ProbeAsync rests on.
            // Timeouts surface as TaskCanceledException with the caller's token *not* cancelled;
            // distinguishing them here keeps a slow game from looking like a user abort.
            return new Response(StatusCode: 0, string.Empty, exception.Message);
        }
    }
}
