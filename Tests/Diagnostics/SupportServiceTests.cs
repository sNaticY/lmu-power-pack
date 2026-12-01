using System.IO.Compression;
using System.Text.Json;
using LMUPowerPack.App.Diagnostics;
using LMUPowerPack.Persistence;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LMUPowerPack.Tests.Diagnostics;

public sealed class SupportServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "support-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Offline_export_reconstructs_only_safe_fields_and_preserves_source_data()
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test", allowNetwork: false);
        var service = new SupportService(new LmuSettingsStore(root), reports);
        Directory.CreateDirectory(service.LogDirectory);
        const string id = "0123456789abcdef0123456789abcdef";
        using (var log = new LocalLogFileProvider(service.LogDirectory))
        {
            log.CreateLogger("LMUPowerPack.App").LogInformation("Application started. Local logs: C:\\Users\\private-player\\logs");
            log.CreateLogger("LMUPowerPack.App.Ui.Career.CareerSessionController").LogError(
                new IOException("private-player secret@example.com token=secret-token"),
                "Career operation dispatch:private-player failed (request private-attempt).");
            log.CreateLogger("ErrorReporting").LogInformation("Error report {Id} queued (CareerReadFailed); delivery is not confirmed.", id);
            log.CreateLogger("LMUPowerPack.App.App").LogError("Formal career workspace could not be loaded during startup.");
            log.CreateLogger("private-player").LogError("private-player");
        }
        var original = File.ReadAllText(Path.Combine(service.LogDirectory, LocalLogFileProvider.FileName));
        File.WriteAllText(Path.Combine(root, "career-private.json"), "private-player");
        File.WriteAllText(Path.Combine(service.LogDirectory, "unexpected.xml"), "private-player");
        var result = await service.ExportAsync();
        using var zip = ZipFile.OpenRead(result.ZipPath);
        Assert.Equal(new[] { "logs.sanitized.txt", "summary.json" },
            zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToArray());
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("private-player", text);
            Assert.DoesNotContain("secret@", text);
            Assert.DoesNotContain("secret-token", text);
            Assert.DoesNotContain("private-attempt", text);
            Assert.DoesNotContain("C:\\Users", text);
        }
        var cleaned = File.ReadAllText(Path.Combine(result.DirectoryPath, "logs.sanitized.txt"));
        Assert.Contains("dispatch: failed", cleaned);
        Assert.Contains("App: Career workspace startup load failed", cleaned);
        Assert.Contains(id, cleaned);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.DirectoryPath, "summary.json")));
        Assert.False(summary.RootElement.GetProperty("errorReportingEnabled").GetBoolean());
        Assert.Contains(id, summary.RootElement.GetProperty("queuedReportIds").ToString());
        Assert.Equal(original, File.ReadAllText(Path.Combine(service.LogDirectory, LocalLogFileProvider.FileName)));
        Assert.Equal("private-player", File.ReadAllText(Path.Combine(root, "career-private.json")));
    }

    [Fact]
    public async Task Export_handles_missing_logs_and_bounds_recent_rotated_records()
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test", allowNetwork: false);
        var service = new SupportService(new LmuSettingsStore(root), reports);
        var empty = await service.ExportAsync();
        Assert.Contains("no_known_records", File.ReadAllText(Path.Combine(empty.DirectoryPath, "summary.json")));
        Directory.CreateDirectory(service.LogDirectory);
        var lines = Enumerable.Range(0, 1000).Select(i =>
            $"{DateTimeOffset.UnixEpoch.AddSeconds(i):O} [Error] LMUPowerPack.App: private-player-{i}");
        File.WriteAllLines(Path.Combine(service.LogDirectory, LocalLogFileProvider.FileName + ".1"), lines);
        File.WriteAllText(Path.Combine(service.LogDirectory, LocalLogFileProvider.FileName),
            $"{DateTimeOffset.UtcNow:O} [Information] LMUPowerPack.App: Application started. Local logs: private-path\n");
        var recent = await service.ExportAsync();
        var output = File.ReadAllLines(Path.Combine(recent.DirectoryPath, "logs.sanitized.txt"));
        Assert.Equal(500, output.Count(line => line.Contains("] Host:")));
        Assert.EndsWith("Host: Application started", output.Last(line => line.Length > 0));
        Assert.DoesNotContain("private-", string.Join('\n', output));
        Assert.NotEqual(empty.ZipPath, recent.ZipPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Feedback_contains_title_and_body_and_only_collects_selected_diagnostics(bool includeDiagnostics)
    {
        using var reports = new ErrorReportingService(new UiPreferencesStore(root), NullLogger.Instance, "test", allowNetwork: false);
        var service = new SupportService(new LmuSettingsStore(root), reports);
        var result = await service.SaveFeedbackAsync(new("My problem", "What happened", includeDiagnostics));
        var text = File.ReadAllText(result.FeedbackPath);
        Assert.StartsWith("# My problem\n\nWhat happened\n", text);
        if (includeDiagnostics)
        {
            Assert.NotNull(result.DiagnosticZipPath);
            Assert.True(File.Exists(result.DiagnosticZipPath));
            Assert.Contains("(diagnostics.zip)", text);
            using var zip = ZipFile.OpenRead(result.DiagnosticZipPath);
            using var summaryReader = new StreamReader(zip.GetEntry("summary.json")!.Open());
            Assert.Contains(reports.BuildId, summaryReader.ReadToEnd().Replace("\\u002B", "+"));
        }
        else
        {
            Assert.Null(result.DiagnosticZipPath);
            Assert.Equal("# My problem\n\nWhat happened\n", text);
            Assert.Equal(new[] { "feedback.md" }, Directory.GetFiles(result.DirectoryPath).Select(Path.GetFileName).ToArray());
        }
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveFeedbackAsync(new("Title", new string('a', 8001), false)));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
