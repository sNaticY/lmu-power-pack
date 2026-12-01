namespace LMUPowerPack.App.Diagnostics;

/// <summary>No message, URL, function name or arbitrary rejection value crosses the JS bridge.</summary>
public sealed record JavaScriptErrorReport(string? Kind, string? ErrorType, JavaScriptErrorFrame[]? Frames)
{
    internal bool IsValid => Kind is "error" or "unhandledrejection"
        && ErrorType is "Error" or "TypeError" or "RangeError" or "ReferenceError" or "SyntaxError"
            or "URIError" or "EvalError" or "AggregateError"
        && Frames is { Length: > 0 and <= 12 }
        && Frames.All(frame => frame is not null
            && frame.File is "map.js" or "dialog.js" or "content-editor.js" or "error-reporting.js"
            && frame.Line is > 0 and <= 1_000_000 && frame.Column is > 0 and <= 1_000_000);
}

public sealed record JavaScriptErrorFrame(string? File, int Line, int Column);
