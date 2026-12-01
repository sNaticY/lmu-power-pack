using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using LMUPowerPack.App.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LMUPowerPack.App.Updates;

public sealed record AvailableRelease(string Tag, DateTimeOffset Published, string Notes)
{
    internal const string Repository = "sNaticY/lmu-power-pack";
    public string ReleasePage => $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(Tag)}";
}

public enum UpdateCheckStatus { NotChecked, Checking, Current, Available, NoPublishedRelease, Unavailable, RateLimited }

public sealed class ReleaseUpdateService : IDisposable
{
    internal const string ApiRoot = $"https://api.github.com/repos/{AvailableRelease.Repository}/releases";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly HttpClient http;
    private readonly ILogger<ReleaseUpdateService> logger;
    private readonly string path;
    private readonly ReleaseVersion? currentVersion;
    private readonly TimeProvider time;
    private UpdatePreferences preferences;
    private UpdateCheckStatus status;

    public ReleaseUpdateService(string root, bool networkAllowed, ILogger<ReleaseUpdateService> logger)
        : this(root, networkAllowed, logger, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        }, ErrorReportPayload.BuildId, TimeProvider.System) { }

    internal ReleaseUpdateService(string root, bool networkAllowed, ILogger<ReleaseUpdateService> logger,
        HttpClient http, string buildId, TimeProvider time)
    {
        path = Path.Combine(root, "updates.json");
        NetworkAllowed = networkAllowed;
        this.logger = logger;
        this.http = http;
        this.time = time;
        BuildId = buildId;
        Version = buildId.Split('+', 2)[0];
        currentVersion = ReleaseVersion.Parse(Version);
        preferences = ReadPreferences();
    }

    public string BuildId { get; }
    public string Version { get; }
    public bool NetworkAllowed { get; }
    public event Action? Changed;

    public (bool Automatic, bool Previews, UpdateCheckStatus Status, AvailableRelease? Release, bool ShowReminder) View
    {
        get
        {
            lock (gate)
            {
                var candidate = preferences.Previews ? preferences.PreviewRelease : preferences.StableRelease;
                var release = candidate is not null && currentVersion is not null
                    && ReleaseVersion.Parse(candidate.Tag) is { } latest && latest.CompareTo(currentVersion) > 0
                    ? candidate : null;
                var show = NetworkAllowed && preferences.Automatic && release is not null
                    && release.Tag != preferences.SkippedTag
                    && (release.Tag != preferences.SnoozedTag || preferences.SnoozeUntil <= time.GetUtcNow());
                var displayedStatus = preferences.RateLimitedUntil > time.GetUtcNow()
                    ? UpdateCheckStatus.RateLimited : status;
                return (preferences.Automatic, preferences.Previews, displayedStatus, release, show);
            }
        }
    }

    public void SetAutomatic(bool value) => Save(p => p with { Automatic = value });
    public void SetPreviews(bool value) => Save(p => p with { Previews = value }, resetStatus: true);
    public void Skip(AvailableRelease release) => Save(p => p with { SkippedTag = release.Tag });
    public void Snooze(AvailableRelease release) => Save(p => p with
    {
        SnoozedTag = release.Tag, SnoozeUntil = time.GetUtcNow().AddDays(1)
    });

    public void OpenDownload(AvailableRelease release)
    {
        if (ReleaseVersion.Parse(release.Tag) is null) throw new ArgumentException("Invalid release tag.");
        using var process = Process.Start(new ProcessStartInfo(release.ReleasePage) { UseShellExecute = true });
    }

    public async Task CheckAsync(bool manual, CancellationToken ct = default)
    {
        if (!NetworkAllowed || currentVersion is null) return;
        bool previews;
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (status == UpdateCheckStatus.Checking || preferences.RateLimitedUntil > now
                || (!manual && (!preferences.Automatic || preferences.NextAutomaticCheck > now))) return;
            previews = preferences.Previews;
            status = UpdateCheckStatus.Checking;
            Persist(preferences with { NextAutomaticCheck = now.AddDays(1) });
        }
        Changed?.Invoke();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                ApiRoot + (previews ? "?per_page=30" : "/latest"));
            request.Headers.UserAgent.ParseAdd("LMUPowerPack");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                lock (gate) status = UpdateCheckStatus.NoPublishedRelease;
                return;
            }
            if (IsRateLimited(response))
            {
                var now = time.GetUtcNow();
                var retry = response.Headers.RetryAfter?.Date ?? now.Add(
                    response.Headers.RetryAfter?.Delta ?? TimeSpan.FromHours(1));
                if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
                    && long.TryParse(reset.FirstOrDefault(), out var seconds) && seconds is >= 0 and <= 253402300799)
                {
                    var resetAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    if (resetAt > retry) retry = resetAt;
                }
                lock (gate)
                {
                    status = UpdateCheckStatus.RateLimited;
                    Persist(preferences with { RateLimitedUntil = retry });
                }
                return;
            }
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var releases = previews
                ? await JsonSerializer.DeserializeAsync<GitHubRelease?[]>(body, Json, ct).ConfigureAwait(false) ?? []
                : [await JsonSerializer.DeserializeAsync<GitHubRelease>(body, Json, ct).ConfigureAwait(false)];
            var latest = SelectRelease(releases, previews);
            if (latest is null && !previews) throw new JsonException("Invalid stable release metadata.");
            lock (gate)
            {
                Persist(previews ? preferences with { PreviewRelease = latest } : preferences with { StableRelease = latest });
                status = preferences.Previews != previews ? UpdateCheckStatus.NotChecked
                    : View.Release is null ? UpdateCheckStatus.Current : UpdateCheckStatus.Available;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (gate) status = UpdateCheckStatus.NotChecked;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            logger.LogInformation("The GitHub update check did not complete ({Failure}).", ex.GetType().Name);
            lock (gate) status = UpdateCheckStatus.Unavailable;
        }
        finally { Changed?.Invoke(); }
    }

    private static AvailableRelease? SelectRelease(IEnumerable<GitHubRelease?> releases, bool previews) =>
        releases.Where(r => r is { Draft: false, PublishedAt: not null } && (previews || !r.Prerelease))
            .Select(r => (Release: r!, Version: ReleaseVersion.Parse(r!.Tag)))
            .Where(item => item.Version is not null && (previews || item.Version.Prerelease.Length == 0))
            .OrderByDescending(item => item.Version)
            .Select(item => new AvailableRelease(item.Release.Tag!, item.Release.PublishedAt!.Value,
                item.Release.Body is { Length: > 12000 } longNotes ? longNotes[..12000] : item.Release.Body ?? ""))
            .FirstOrDefault();

    private static bool IsRateLimited(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.StatusCode == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null
                || response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) && values.Contains("0")));

    private UpdatePreferences ReadPreferences()
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length <= 256 * 1024
                ? JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(path), Json) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogInformation("Update preferences could not be read ({Failure}).", ex.GetType().Name);
            return new();
        }
    }

    private void Save(Func<UpdatePreferences, UpdatePreferences> change, bool resetStatus = false)
    {
        lock (gate)
        {
            Persist(change(preferences));
            if (resetStatus && status != UpdateCheckStatus.Checking) status = UpdateCheckStatus.NotChecked;
        }
        Changed?.Invoke();
    }

    private void Persist(UpdatePreferences next)
    {
        preferences = next;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Update preferences could not be saved ({Failure}).", ex.GetType().Name);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => http.Dispose();

    private sealed record UpdatePreferences(bool Automatic = false, bool Previews = false,
        DateTimeOffset NextAutomaticCheck = default, DateTimeOffset RateLimitedUntil = default,
        AvailableRelease? StableRelease = null, AvailableRelease? PreviewRelease = null,
        string? SkippedTag = null, string? SnoozedTag = null, DateTimeOffset SnoozeUntil = default);

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt, string? Body);
}
