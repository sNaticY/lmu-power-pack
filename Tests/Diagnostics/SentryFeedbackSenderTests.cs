using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using LMUPowerPack.App.Diagnostics;
using LMUPowerPack.Persistence;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LMUPowerPack.Tests.Diagnostics;

public sealed class SentryFeedbackSenderTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "feedback-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_submission_works_with_automatic_reporting_off_and_sends_only_selected_diagnostics(bool diagnostics)
    {
        var preferences = new UiPreferencesStore(root);
        preferences.SaveErrorReporting(false);
        using var reports = new ErrorReportingService(preferences, NullLogger.Instance, "test");
        var support = new SupportService(new LmuSettingsStore(root), reports);
        Directory.CreateDirectory(support.LogDirectory);
        File.WriteAllText(Path.Combine(support.LogDirectory, LocalLogFileProvider.FileName),
            $"{DateTimeOffset.UtcNow:O} [Information] LMUPowerPack.App: Application started. Local logs: C:\\Users\\private-player\\secret\n");
        File.WriteAllText(Path.Combine(root, "career.json"), "private-player secret-player-data");
        var draft = new FeedbackDraft("测试 😀", "Details\nSecond line", diagnostics);
        var local = await support.SaveFeedbackAsync(draft);
        var handler = new RecordingHandler();
        using var sender = new SentryFeedbackSender(reports, new HttpClient(handler));
        var prepared = await sender.PrepareAsync(draft, local);
        Assert.Empty(handler.Requests);
        Assert.False(prepared.Accepted);
        await sender.SendAsync(prepared);
        Assert.True(prepared.Accepted);
        Assert.False(reports.IsEnabled);
        Assert.False(new UiPreferencesStore(root).ErrorReporting);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(SentryFeedbackSender.Endpoint, request.Endpoint);
        Assert.Equal("application/x-sentry-envelope", request.ContentType);
        var (header, items) = ReadEnvelope(request.Bytes);
        Assert.Equal(prepared.ReportId, header.GetProperty("event_id").GetString());
        Assert.Equal(ErrorReportingService.Dsn, header.GetProperty("dsn").GetString());
        Assert.Equal(diagnostics ? 2 : 1, items.Count);
        Assert.Equal("feedback", items[0].Header.GetProperty("type").GetString());
        using var payload = JsonDocument.Parse(items[0].Bytes);
        var json = payload.RootElement;
        Assert.Equal(prepared.ReportId, json.GetProperty("event_id").GetString());
        Assert.Equal("测试 😀\n\nDetails\nSecond line", json.GetProperty("contexts").GetProperty("feedback").GetProperty("message").GetString());
        Assert.Equal(reports.Release, json.GetProperty("release").GetString());
        Assert.Equal("test", json.GetProperty("environment").GetString());
        Assert.False(json.TryGetProperty("user", out _));
        Assert.False(json.TryGetProperty("request", out _));
        Assert.False(json.GetProperty("contexts").TryGetProperty("trace", out _));
        Assert.DoesNotContain("private-player", Encoding.UTF8.GetString(items[0].Bytes));
        if (diagnostics)
        {
            Assert.Equal("attachment", items[1].Header.GetProperty("type").GetString());
            Assert.Equal("diagnostics.zip", items[1].Header.GetProperty("filename").GetString());
            Assert.Equal(await File.ReadAllBytesAsync(local.DiagnosticZipPath!), items[1].Bytes);
            using var zip = new ZipArchive(new MemoryStream(items[1].Bytes));
            Assert.Equal(2, zip.Entries.Count);
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                Assert.DoesNotContain("private-player", await reader.ReadToEndAsync());
            }
        }
        Assert.True(File.Exists(local.FeedbackPath));
        Assert.Equal("private-player secret-player-data", File.ReadAllText(Path.Combine(root, "career.json")));
    }

    [Fact]
    public async Task Rejected_submission_keeps_local_copy_and_retries_with_same_id_without_resending_after_acceptance()
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test");
        var support = new SupportService(new LmuSettingsStore(root), reports);
        var draft = new FeedbackDraft("Retry", "Keep this report", true);
        var local = await support.SaveFeedbackAsync(draft);
        var handler = new RecordingHandler { Status = HttpStatusCode.TooManyRequests };
        using var sender = new SentryFeedbackSender(reports, new HttpClient(handler));
        var prepared = await sender.PrepareAsync(draft, local);
        await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(prepared));
        Assert.False(prepared.Accepted);
        Assert.True(File.Exists(local.FeedbackPath));
        Assert.True(File.Exists(local.DiagnosticZipPath));
        handler.Status = HttpStatusCode.OK;
        await sender.SendAsync(prepared);
        await sender.SendAsync(prepared);
        Assert.Equal(2, handler.Requests.Count);
        var first = ReadEnvelope(handler.Requests[0].Bytes);
        var retry = ReadEnvelope(handler.Requests[1].Bytes);
        Assert.Equal(first.Header.GetProperty("event_id").GetString(), retry.Header.GetProperty("event_id").GetString());
        Assert.Equal(first.Items[0].Bytes, retry.Items[0].Bytes);
        Assert.Equal(first.Items[1].Bytes, retry.Items[1].Bytes);
    }

    [Fact]
    public async Task Successful_HTTP_with_attachment_quota_rejection_is_not_claimed_as_complete()
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test");
        var support = new SupportService(new LmuSettingsStore(root), reports);
        var draft = new FeedbackDraft("Quota", "No silent loss of diagnostics", true);
        var local = await support.SaveFeedbackAsync(draft);
        var handler = new RecordingHandler { RateLimits = "60:attachment:organization:quota" };
        using var sender = new SentryFeedbackSender(reports, new HttpClient(handler));
        var prepared = await sender.PrepareAsync(draft, local);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(prepared));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.False(prepared.Accepted);
        Assert.True(File.Exists(local.DiagnosticZipPath));
    }

    [Fact]
    public async Task Offline_window_blocks_manual_network_and_oversized_feedback_can_still_be_saved_locally()
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test", allowNetwork: false);
        var support = new SupportService(new LmuSettingsStore(root), reports);
        var handler = new RecordingHandler();
        using var sender = new SentryFeedbackSender(reports, new HttpClient(handler));
        var draft = new FeedbackDraft("Title", "Message", false);
        var local = await support.SaveFeedbackAsync(draft);
        var prepared = await sender.PrepareAsync(draft, local);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(prepared));
        Assert.Empty(handler.Requests);
        var longDraft = draft with { Body = new string('a', 4096) };
        var longLocal = await support.SaveFeedbackAsync(longDraft);
        await Assert.ThrowsAsync<ArgumentException>(() => sender.PrepareAsync(longDraft, longLocal));
        Assert.Contains(longDraft.Body, File.ReadAllText(longLocal.FeedbackPath));
        Assert.True(SentryFeedbackSender.MessageFits(draft with { Body = new string('a', 4089) }));
        Assert.Equal(4, SentryFeedbackSender.MessageLength(new("😀", "😀", false)));
        Assert.False(SentryFeedbackSender.MessageFits(draft with { Body = string.Concat(Enumerable.Repeat("😀", 2000)) }));
    }

    private static (JsonElement Header, List<(JsonElement Header, byte[] Bytes)> Items) ReadEnvelope(byte[] bytes)
    {
        var offset = 0;
        JsonElement Line()
        {
            var end = Array.IndexOf(bytes, (byte)'\n', offset);
            Assert.True(end >= offset);
            using var json = JsonDocument.Parse(bytes.AsMemory(offset, end - offset));
            offset = end + 1;
            return json.RootElement.Clone();
        }
        var header = Line();
        var items = new List<(JsonElement Header, byte[] Bytes)>();
        while (offset < bytes.Length)
        {
            var item = Line();
            var length = item.GetProperty("length").GetInt32();
            items.Add((item, bytes.AsSpan(offset, length).ToArray()));
            offset += length;
            Assert.Equal((byte)'\n', bytes[offset++]);
        }
        return (header, items);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal string? RateLimits { get; set; }
        internal List<(Uri? Endpoint, string? ContentType, byte[] Bytes)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.RequestUri, request.Content?.Headers.ContentType?.MediaType,
                await request.Content!.ReadAsByteArrayAsync(token)));
            var response = new HttpResponseMessage(Status);
            if (RateLimits is not null) response.Headers.TryAddWithoutValidation("X-Sentry-Rate-Limits", RateLimits);
            return response;
        }
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
