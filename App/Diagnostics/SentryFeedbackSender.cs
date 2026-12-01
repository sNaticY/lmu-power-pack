using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LMUPowerPack.App.Diagnostics;

/// <summary>A frozen, locally saved feedback submission. Explicit retries keep its event ID and bytes.</summary>
public sealed class PreparedFeedback
{
    public FeedbackDraft Draft { get; }
    public FeedbackExport LocalCopy { get; }
    public string ReportId { get; }
    public bool Accepted { get; internal set; }
    internal byte[] Items { get; }

    internal PreparedFeedback(FeedbackDraft draft, FeedbackExport localCopy, string reportId, byte[] items)
        => (Draft, LocalCopy, ReportId, Items) = (draft, localCopy, reportId, items);
}

/// <summary>
/// Explicit manual feedback only. Uses Sentry's public feedback envelope protocol, independently of
/// automatic error-reporting consent. No SDK enrichment, background queue, or automatic retries.
/// </summary>
public sealed class SentryFeedbackSender : IDisposable
{
    public const int MaxMessageCharacters = 4096;
    // Leave room for the feedback context keys within Relay's shared 8 KiB normalization budget.
    private const int MaxMessageUtf8Bytes = 8000;
    private const int MaxAttachmentBytes = 2 * 1024 * 1024;
    private static readonly Uri Dsn = new(ErrorReportingService.Dsn);
    internal static readonly Uri Endpoint = new($"{Dsn.Scheme}://{Dsn.Host}/api{Dsn.AbsolutePath}/envelope/");
    private readonly ErrorReportingService reports;
    private readonly HttpClient http;
    private readonly SemaphoreSlim sending = new(1, 1);

    public bool IsAvailable => reports.NetworkAllowed;

    public SentryFeedbackSender(ErrorReportingService reports)
        : this(reports, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(25) }) { }

    internal SentryFeedbackSender(ErrorReportingService reports, HttpClient http)
        => (this.reports, this.http) = (reports, http);

    private static string Message(FeedbackDraft draft) => draft.Title + "\n\n" + draft.Body;
    public static int MessageLength(FeedbackDraft draft) => Message(draft).EnumerateRunes().Count();
    public static bool MessageFits(FeedbackDraft draft) => MessageLength(draft) <= MaxMessageCharacters
        && Encoding.UTF8.GetByteCount(Message(draft)) <= MaxMessageUtf8Bytes;

    public async Task<PreparedFeedback> PrepareAsync(FeedbackDraft draft, FeedbackExport localCopy,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(draft.Title) || string.IsNullOrWhiteSpace(draft.Body)
            || draft.Title.Length > 200 || draft.Body.Length > 8000 || !MessageFits(draft))
            throw new ArgumentException("Feedback needs a title and message within the sending limits.", nameof(draft));
        if (draft.IncludeDiagnostics != (localCopy.DiagnosticZipPath is not null))
            throw new ArgumentException("Feedback diagnostics do not match the local copy.", nameof(localCopy));

        var id = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            event_id = id, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            platform = "csharp", level = "info", release = reports.Release, environment = reports.EnvironmentName,
            contexts = new { feedback = new { message = Message(draft) } },
            tags = new { source = "app_feedback", diagnostics = draft.IncludeDiagnostics ? "included" : "none" }
        });
        using var items = new MemoryStream();
        WriteLine(items, new { type = "feedback", length = payload.Length });
        items.Write(payload);
        items.WriteByte((byte)'\n');
        if (localCopy.DiagnosticZipPath is { } path)
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaxAttachmentBytes)
                throw new InvalidDataException("Diagnostic ZIP exceeds the attachment limit.");
            var bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            WriteLine(items, new
            {
                type = "attachment", length = bytes.Length, filename = "diagnostics.zip",
                content_type = "application/zip", attachment_type = "event.attachment"
            });
            items.Write(bytes);
            items.WriteByte((byte)'\n');
        }
        return new(draft, localCopy, id, items.ToArray());
    }

    public async Task SendAsync(PreparedFeedback feedback, CancellationToken token = default)
    {
        if (!IsAvailable) throw new InvalidOperationException("Manual feedback is disabled in this offline test window.");
        await sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (feedback.Accepted) return;
            using var envelope = new MemoryStream();
            WriteLine(envelope, new { event_id = feedback.ReportId, dsn = ErrorReportingService.Dsn, sent_at = DateTimeOffset.UtcNow });
            envelope.Write(feedback.Items);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            request.Content = new ByteArrayContent(envelope.ToArray());
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-sentry-envelope");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Sentry did not accept the feedback request.", null, response.StatusCode);
            // Relay can return 200 while reporting a quota rejection for one envelope item.
            if (response.Headers.TryGetValues("X-Sentry-Rate-Limits", out var limits)
                && limits.SelectMany(value => value.Split(',')).Any(value => AppliesToFeedback(value, feedback.Draft.IncludeDiagnostics)))
                throw new HttpRequestException("Sentry reported a feedback or attachment quota limit.", null, HttpStatusCode.TooManyRequests);
            feedback.Accepted = true;
        }
        finally { sending.Release(); }
    }

    private static bool AppliesToFeedback(string limit, bool hasAttachment)
    {
        var parts = limit.Trim().Split(':');
        if (parts.Length < 2) return false;
        return parts[1].Length == 0 || parts[1].Split(';').Any(category =>
            category.Trim() is "feedback" or "user_report" || (hasAttachment && category.Trim() == "attachment"));
    }

    private static void WriteLine(Stream stream, object value)
    {
        stream.Write(JsonSerializer.SerializeToUtf8Bytes(value));
        stream.WriteByte((byte)'\n');
    }

    public void Dispose() { http.Dispose(); sending.Dispose(); }
}
