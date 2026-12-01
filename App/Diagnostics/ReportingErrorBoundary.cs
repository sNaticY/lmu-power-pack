using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace LMUPowerPack.App.Diagnostics;

/// <summary>Owns component render, lifecycle and event failures, including awaited JS interop.</summary>
public sealed class ReportingErrorBoundary : ErrorBoundary
{
    [Inject] public ErrorReportingService Reports { get; set; } = default!;
    [Inject] public ILogger<ReportingErrorBoundary> Logger { get; set; } = default!;
    public string? ReportId { get; private set; }

    protected override Task OnErrorAsync(Exception exception)
    {
        Logger.LogError(exception, "Unhandled UI failure at the component boundary.");
        ReportId = Reports.Capture(exception is JSException ? ErrorReportCode.JsInteropFailed : ErrorReportCode.UiUnhandled,
            exception);
        return Task.CompletedTask;
    }
}
