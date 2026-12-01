using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Sentry;

namespace LMUPowerPack.App.Diagnostics;

public enum ErrorReportCode
{
    HostStartupFailed, HostUnhandled, BackgroundTaskFailed, CareerReadFailed, DiagnosticTest,
    UiUnhandled, JsInteropFailed, JavaScriptError, JavaScriptUnhandledRejection
}

/// <summary>Builds the entire outbound allowlist. Exception messages, Data and source paths never enter it.</summary>
internal static class ErrorReportPayload
{
    internal const int MaxPayloadBytes = 32 * 1024;
    internal static string BuildId => typeof(ErrorReportPayload).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    internal static string Release => "lmupowerpack@" + BuildId;

    internal static (SentryId Id, string Json) Create(ErrorReportCode code, Exception exception, string environment,
        int suppressed)
    {
        var exceptions = new List<object>();
        for (Exception? current = exception; current is not null && exceptions.Count < 3; current = current.InnerException)
        {
            var frames = new StackTrace(current, true).GetFrames().Take(24).Reverse().Select(frame =>
            {
                var method = frame.GetMethod();
                var file = frame.GetFileName();
                // PathMap builds retain repository paths; other builds retain only a source filename.
                file = file?.Replace('\\', '/');
                if (file is not null && !file.StartsWith("/src/", StringComparison.Ordinal))
                    file = file[(file.LastIndexOf('/') + 1)..];
                return new
                {
                    filename = file,
                    function = Limit(method?.DeclaringType?.FullName + "." + method?.Name),
                    module = Limit(method?.Module.Assembly.GetName().Name),
                    lineno = frame.GetFileLineNumber() > 0 ? (int?)frame.GetFileLineNumber() : null,
                    in_app = method?.Module.Assembly == typeof(ErrorReportPayload).Assembly
                };
            }).ToArray();
            exceptions.Add(new
            {
                type = Limit(current.GetType().Name),
                module = Limit(current.GetType().Namespace),
                value = code.ToString(),
                stacktrace = new { frames }
            });
        }
        return Serialize(code, environment, suppressed, exceptions, "csharp");
    }

    internal static (SentryId Id, string Json) Create(JavaScriptErrorReport report, ErrorReportCode code,
        string environment, int suppressed) => Serialize(code, environment, suppressed, new object[]
        {
            new
            {
                type = report.ErrorType,
                value = code.ToString(),
                stacktrace = new
                {
                    frames = report.Frames!.Reverse().Select(frame => new
                    {
                        filename = frame.File, lineno = frame.Line, colno = frame.Column, in_app = true
                    }).ToArray()
                }
            }
        }, "javascript");

    private static (SentryId Id, string Json) Serialize(ErrorReportCode code, string environment,
        int suppressed, object exceptions, string platform)
    {
        var id = new SentryId(Guid.NewGuid());
        var json = JsonSerializer.Serialize(new
        {
            event_id = id.ToString(),
            timestamp = DateTimeOffset.UtcNow,
            platform,
            level = code == ErrorReportCode.HostUnhandled ? "fatal" : "error",
            release = Release,
            environment,
            exception = new { values = exceptions },
            fingerprint = new[] { code.ToString(), "{{ default }}" },
            tags = new Dictionary<string, string>
            {
                ["error_code"] = code.ToString(),
                ["operation"] = code switch
                {
                    ErrorReportCode.CareerReadFailed => "career_read",
                    ErrorReportCode.UiUnhandled or ErrorReportCode.JsInteropFailed => "ui",
                    ErrorReportCode.JavaScriptError or ErrorReportCode.JavaScriptUnhandledRejection => "javascript",
                    _ => "host"
                },
                ["stage"] = code switch
                {
                    ErrorReportCode.HostStartupFailed => "startup",
                    ErrorReportCode.UiUnhandled => "component_boundary",
                    ErrorReportCode.JsInteropFailed => "js_interop",
                    ErrorReportCode.JavaScriptError => "script_error",
                    ErrorReportCode.JavaScriptUnhandledRejection => "unhandled_rejection",
                    _ => "operation_boundary"
                },
                ["operation_id"] = Guid.NewGuid().ToString("N"),
                ["suppressed_repeats"] = suppressed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["lmu_version"] = "unknown", ["bridge_version"] = "unknown", ["compatibility"] = "unknown"
            },
            contexts = new
            {
                os = new { name = "Windows", version = Environment.OSVersion.Version.ToString() },
                runtime = new { name = ".NET", version = Environment.Version.ToString() },
                app_runtime = new { architecture = RuntimeInformation.ProcessArchitecture.ToString() }
            }
        });
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxPayloadBytes)
            throw new InvalidDataException("Error report exceeds the payload limit.");
        return (id, json);
    }

    internal static SentryEvent Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return SentryEvent.FromJson(document.RootElement);
    }

    private static string? Limit(string? value) => value is { Length: > 180 } ? value[..180] : value;
}
