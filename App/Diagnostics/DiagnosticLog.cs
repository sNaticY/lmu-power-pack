using System.Globalization;
using System.Text.RegularExpressions;

namespace LMUPowerPack.App.Diagnostics;

/// <summary>Reconstructs bounded diagnostic records from known fields; never exports free text.</summary>
internal static partial class DiagnosticLog
{
    internal static string? Clean(string line)
    {
        var match = Header().Match(line);
        if (!match.Success || !DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var time)) return null;
        var category = match.Groups[3].Value switch
        {
            "LMUPowerPack.App" => "Host",
            "LMUPowerPack.App.App" => "App",
            "ErrorReporting" => "ErrorReporting",
            "LMUPowerPack.App.Diagnostics.ReportingErrorBoundary" => "UI",
            "LMUPowerPack.App.Ui.LmuUiOperationController" => "LMU",
            "LMUPowerPack.App.Ui.Career.CareerSessionController" => "Career",
            "LMUPowerPack.App.Ui.Official.OfficialSessionController" => "Official",
            _ => null
        };
        if (category is null) return null;
        var message = match.Groups[4].Value;
        var detail = "Details omitted";
        var report = QueuedReport().Match(message);
        if (category == "ErrorReporting" && report.Success
            && Enum.TryParse<ErrorReportCode>(report.Groups[2].Value, out var code) && Enum.IsDefined(code))
            detail = $"Report {report.Groups[1].Value} queued ({code}); delivery not confirmed";
        else if (category is "Career" or "Official" or "LMU")
        {
            var operation = Operation().Match(message);
            if (operation.Success)
            {
                var name = operation.Groups[1].Value;
                // Operation keys can contain career/attempt IDs. Only the fixed prefix survives.
                if (name is "dispatch" or "settle" or "close" or "lifecycle" or "native-recovery"
                    or "load" or "select" or "decide" or "start run" or "resume monitoring")
                    detail = name + ": " + operation.Groups[2].Value;
            }
        }
        else if (category == "Host" && message.StartsWith("Application started. Local logs:", StringComparison.Ordinal))
            detail = "Application started";
        else if (category == "App" && message == "Formal career workspace could not be loaded during startup.")
            detail = "Career workspace startup load failed";
        else if (category == "UI") detail = "Component boundary failure";
        return $"{time:O} [{match.Groups[2].Value}] {category}: {detail}";
    }

    [GeneratedRegex(@"^(\S+) \[(Trace|Debug|Information|Warning|Error|Critical)\] ([A-Za-z0-9_.]+): (.*)$", RegexOptions.NonBacktracking)]
    private static partial Regex Header();
    [GeneratedRegex(@"^Error report ([a-f0-9]{32}) queued \(([A-Za-z]+)\); delivery is not confirmed\.$", RegexOptions.NonBacktracking)]
    private static partial Regex QueuedReport();
    [GeneratedRegex(@"^(?:Career operation|Official operation|LMU UI operation) ([a-z -]+)(?::\S+)? (started|completed|failed|was canceled|stopped after cancellation)(?: |\.|$)", RegexOptions.NonBacktracking)]
    private static partial Regex Operation();
}
