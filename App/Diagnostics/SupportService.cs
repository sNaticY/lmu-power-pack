using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Diagnostics;

public sealed record DiagnosticFile(string Name, int Bytes);
public sealed record DiagnosticExport(string DirectoryPath, string ZipPath, IReadOnlyList<DiagnosticFile> Files);
public sealed record FeedbackDraft(string Title, string Body, bool IncludeDiagnostics);
public sealed record FeedbackExport(string DirectoryPath, string FeedbackPath, string? DiagnosticZipPath);

/// <summary>Explicit local exports only. Does not send, inspect saves, or operate the game.</summary>
public sealed class SupportService(LmuSettingsStore settings, ErrorReportingService reports)
{
    public const string RepositoryUrl = "https://github.com/sNaticY/lmu-power-pack";
    public const string IssueUrl = RepositoryUrl + "/issues/new?template=bug_report.yml";
    private const int MaxLogBytesPerFile = 128 * 1024;
    private const int MaxLogRecords = 500;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    public string LogDirectory => Path.Combine(settings.DirectoryPath, "logs");
    public string ExportDirectory => Path.Combine(settings.DirectoryPath, "diagnostics", "exports");

    public Task<DiagnosticExport> ExportAsync() => Task.Run(() =>
    {
        var logs = ReadLogs();
        var ids = logs.Records.SelectMany(line => Regex.Matches(line, @"\b[a-f0-9]{32}\b")
            .Select(match => match.Value)).Append(reports.LastReportId ?? "")
            .Where(IsReportId).Distinct().TakeLast(20).ToArray();
        var summary = new
        {
            format = "lmupowerpack.diagnostics.v1", createdUtc = DateTimeOffset.UtcNow,
            appBuild = reports.BuildId, environment = reports.EnvironmentName,
            windowsVersion = Environment.OSVersion.Version.ToString(),
            runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            lmu = ReadLmuSummary(), bridge = ReadBridgeSummary(),
            errorReportingEnabled = reports.IsEnabled, queuedReportIds = ids.Length > 0 ? ids : null,
            logStatus = logs.Status, logRecords = logs.Records.Length
        };
        var files = new Dictionary<string, string>
        {
            ["summary.json"] = JsonSerializer.Serialize(summary, JsonOptions),
            ["logs.sanitized.txt"] = string.Join('\n', logs.Records) + "\n"
        };
        var directory = Path.Combine(ExportDirectory, NewName("diagnostics"));
        Directory.CreateDirectory(directory);
        foreach (var (name, content) in files) File.WriteAllText(Path.Combine(directory, name), content, new UTF8Encoding(false));
        var zipPath = Path.Combine(directory, "diagnostics.zip");
        // An explicit entry list prevents incidental files in the directory from entering the ZIP.
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        return new DiagnosticExport(directory, zipPath,
            files.Select(file => new DiagnosticFile(file.Key, Encoding.UTF8.GetByteCount(file.Value))).ToArray());
    });

    public async Task<FeedbackExport> SaveFeedbackAsync(FeedbackDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Title) || string.IsNullOrWhiteSpace(draft.Body))
            throw new ArgumentException("Feedback needs a title and body.");
        var content = FormatFeedback(draft);
        // Only an explicit selection reads logs or collects local diagnostic context.
        var diagnostics = draft.IncludeDiagnostics ? await ExportAsync().ConfigureAwait(false) : null;
        return await Task.Run(() =>
        {
            var directory = diagnostics?.DirectoryPath ?? Path.Combine(ExportDirectory, NewName("feedback"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "feedback.md");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(content);
            return new FeedbackExport(directory, path, diagnostics?.ZipPath);
        }).ConfigureAwait(false);
    }

    internal string FormatFeedback(FeedbackDraft draft)
    {
        if (draft.Title.Length > 200 || draft.Body.Length > 8000)
            throw new ArgumentException("Feedback exceeds the field limit.");
        return $"# {draft.Title}\n\n{draft.Body}\n"
            + (draft.IncludeDiagnostics ? "\n[Diagnostics / 诊断附件](diagnostics.zip)\n" : "");
    }

    private (string[] Records, string Status) ReadLogs()
    {
        var records = new Queue<string>();
        var unavailable = false;
        for (var index = LocalLogFileProvider.DefaultMaxFileCount - 1; index >= 0; index--)
        {
            var path = Path.Combine(LogDirectory, LocalLogFileProvider.FileName + (index == 0 ? "" : "." + index));
            try
            {
                if (!File.Exists(path)) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { unavailable = true; continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var offset = Math.Max(0, stream.Length - MaxLogBytesPerFile);
                stream.Position = offset;
                var bytes = new byte[(int)Math.Min(stream.Length, MaxLogBytesPerFile)];
                var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                var lines = Encoding.UTF8.GetString(bytes, 0, read).Split('\n');
                // The first line may start partway through a record when reading the tail.
                foreach (var line in lines.Skip(offset > 0 ? 1 : 0))
                    if (DiagnosticLog.Clean(line.TrimEnd('\r')) is { } clean)
                    {
                        records.Enqueue(clean);
                        if (records.Count > MaxLogRecords) records.Dequeue();
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unavailable = true; }
        }
        return (records.ToArray(), unavailable ? "partially_unavailable" : records.Count == 0 ? "no_known_records" : "available");
    }

    private object ReadLmuSummary()
    {
        string? version = null;
        var compatibility = "not_configured";
        try
        {
            var directory = settings.CurrentInstallDirectory;
            if (!string.IsNullOrWhiteSpace(directory))
            {
                var executable = Path.Combine(directory, "Le Mans Ultimate.exe");
                if (File.Exists(executable))
                {
                    var info = FileVersionInfo.GetVersionInfo(executable);
                    version = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
                }
                compatibility = "files_missing";
                if (File.Exists(executable) && File.Exists(Path.Combine(directory, "cohtml.WindowsDesktop.dll"))
                    && File.Exists(Path.Combine(directory, "Bin", "UI.zip")))
                {
                    compatibility = "unsupported_files";
                    LmuGameContextBridge.CheckGameFiles(directory);
                    compatibility = "supported_file_hashes";
                }
            }
        }
        catch (InvalidOperationException) { /* Production hash mismatch: keep unsupported_files. */ }
        catch (Exception) { compatibility = "unavailable"; }
        return new { version, fileCompatibility = compatibility };
    }

    private static object? ReadBridgeSummary()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "native", "latest.json");
            if (new FileInfo(path).Length > 16 * 1024) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var schema = json.RootElement.GetProperty("schema").GetString();
            var hash = json.RootElement.GetProperty("sha256").GetString();
            if (schema == "lmu.context.bridge.v2" && hash is { Length: 64 } && hash.All(Uri.IsHexDigit))
                return new { protocol = schema, sha256 = hash.ToLowerInvariant() };
        }
        catch (Exception) { /* Metadata is optional; never copy arbitrary manifest text. */ }
        return null;
    }

    private static bool IsReportId(string value) => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string NewName(string prefix) => $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";

    public void OpenLogs() { Directory.CreateDirectory(LogDirectory); Open(LogDirectory); }
    public void OpenExports() { Directory.CreateDirectory(ExportDirectory); Open(ExportDirectory); }
    public void OpenFeedbackFolder(FeedbackExport feedback) => Open(feedback.DirectoryPath);
    public void OpenIssue() => Open(IssueUrl);
    public void OpenEmail() => Open($"mailto:{ErrorReportingService.ContactEmail}?subject=LMU%20Power%20Pack%20feedback");
    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
