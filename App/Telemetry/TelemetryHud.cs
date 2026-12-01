using System.Runtime.InteropServices;
using LMUPowerPack.Ui;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LMUPowerPack.Telemetry;

/// <summary>Small Windows-only badge: translucent, topmost, click-through, never activates.
/// A dedicated native message loop keeps the game HUD independent of the main webview.</summary>
public sealed class TelemetryHud(TelemetryCaptureService capture, HudPreferencesStore preferences, UiText text,
    ILogger<TelemetryHud>? logger = null) : IDisposable
{
    private TelemetryCaptureService Capture { get; } = capture;
    private HudPreferencesStore Preferences { get; } = preferences;
    private UiText Text { get; } = text;
    private readonly ILogger<TelemetryHud> _logger = logger ?? NullLogger<TelemetryHud>.Instance;
    private const int BadgeWidth = 370, BadgeHeight = 38;
    private nint lastGameWindow;
    private DateTime nextWindowSearch;
    private Thread? thread;
    private nint window;
    private uint threadId;
    private bool subscribedToLanguage;
    private readonly WndProc callback = WindowProc;
    private const uint TickMessage = 0x0113;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, TelemetryHud> Sources = new();
    private readonly object lifecycle = new();
    private readonly ManualResetEventSlim messageLoopReady = new(false);
    private readonly ManualResetEventSlim stopped = new(false);
    private bool started;
    private bool disposed;
    private int stopRequested;
    private string? error;
    public string? Error => Volatile.Read(ref error);
    internal bool MessageLoopReady => messageLoopReady.IsSet;
    internal bool Stopped => stopped.IsSet;

    public void Start()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (lifecycle)
        {
            if (disposed) throw new ObjectDisposedException(nameof(TelemetryHud));
            if (started) return;
            started = true;
            if (!subscribedToLanguage)
            {
                // The HUD paints independently of the webview; a language change must repaint the
                // current capture status immediately instead of waiting for the next telemetry update.
                Text.Changed += LanguageChanged;
                subscribedToLanguage = true;
            }
            thread = new Thread(Run) { IsBackground = true, Name = "PowerPack status HUD" };
            try { thread.Start(); }
            catch (Exception ex)
            {
                RecordFailure("The telemetry HUD thread could not start.", ex);
                messageLoopReady.Set();
                stopped.Set();
                return;
            }
        }
        // Start returns only once the message queue exists, so an immediate Dispose can post WM_QUIT
        // without racing thread startup.
        if (!messageLoopReady.Wait(TimeSpan.FromSeconds(2)))
            RecordFailure("The telemetry HUD message loop did not become ready within 2 seconds.", warning: true);
    }

    private void LanguageChanged()
    {
        var hwnd = window;
        if (hwnd != 0) InvalidateRect(hwnd, 0, false);
    }

    private void Run()
    {
        try
        {
            Volatile.Write(ref threadId, GetCurrentThreadId());
            // Coordinates and saved offsets are physical pixels on the game's monitor.
            SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            var className = "PowerPackTelemetryHud-" + Guid.NewGuid().ToString("N");
            var wc = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Proc = callback,
                Instance = GetModuleHandle(null), ClassName = className };
            if (RegisterClassEx(ref wc) == 0) throw new System.ComponentModel.Win32Exception();
            try
            {
                // WS_EX_TOPMOST | TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE; WS_POPUP.
                window = CreateWindowEx(0x080800A8, className, "PowerPack recording status", 0x80000000,
                    24, 24, BadgeWidth, BadgeHeight, 0, 0, wc.Instance, 0);
                if (window == 0) throw new System.ComponentModel.Win32Exception();
                Sources[window] = this;
                SetLayeredWindowAttributes(window, 0, 225, 2);
                if (SetTimer(window, 1, 250, 0) == 0) throw new System.ComponentModel.Win32Exception();
                // The queue now exists; Dispose may safely post WM_QUIT. A stop requested while the
                // thread was still starting is honoured here instead of being lost.
                messageLoopReady.Set();
                if (Volatile.Read(ref stopRequested) != 0) PostQuitMessage(0);
                while (GetMessage(out var message, 0, 0, 0) > 0)
                { TranslateMessage(ref message); DispatchMessage(ref message); }
            }
            finally
            {
                if (window != 0) { Sources.TryRemove(window, out _); DestroyWindow(window); window = 0; }
                UnregisterClass(className, wc.Instance);
            }
        }
        catch (Exception ex) { RecordFailure("The telemetry HUD failed: " + ex.Message, ex); }
        finally
        {
            // Wake a Start/Dispose waiter even when window creation failed before the loop started.
            // Only the native thread destroys its window; Dispose never calls DestroyWindow.
            messageLoopReady.Set();
            stopped.Set();
        }
    }

    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message == 0x0084) return -1; // HTTRANSPARENT
        if (message == 0x0021) return 3; // MA_NOACTIVATE
        if (message == TickMessage && Sources.TryGetValue(hwnd, out var hud))
        {
            var game = hud.ResolveGameWindow();
            var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (game != 0 && IsWindow(game) && IsWindowVisible(game) && !IsIconic(game)
                && GetForegroundWindow() == game
                && GetMonitorInfo(MonitorFromWindow(game, 2), ref monitor)
                && GetWindowRect(game, out var gameRect)
                && CoversScreen(gameRect.Left, gameRect.Top, gameRect.Right, gameRect.Bottom,
                    monitor.Bounds.Left, monitor.Bounds.Top, monitor.Bounds.Right, monitor.Bounds.Bottom))
            {
                var rect = monitor.Bounds;
                var position = Position(hud.Preferences.Current, rect.Left, rect.Top, rect.Right, rect.Bottom);
                // Reassert TOPMOST even if LMU or another window changes its z-order. Never activate.
                SetWindowPos(hwnd, -1, position.X, position.Y, BadgeWidth, BadgeHeight, 0x0050);
                InvalidateRect(hwnd, 0, false);
            }
            else ShowWindow(hwnd, 0);
            return 0;
        }
        if (message == 0x000F && Sources.TryGetValue(hwnd, out hud))
        {
            var capture = hud.Capture;
            var dc = BeginPaint(hwnd, out var paint);
            try
            {
                GetClientRect(hwnd, out var rect);
                var brush = CreateSolidBrush(0x00241B16);
                FillRect(dc, ref rect, brush); DeleteObject(brush);
                SetBkMode(dc, 1);
                SetTextColor(dc, capture.Status.State == "Recording" ? 0x00ACED8Cu : 0x00D8DCFFu);
                var font = CreateFont(-16, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Microsoft YaHei UI");
                var old = SelectObject(dc, font);
                rect.Left = 12;
                DrawText(dc, TelemetryDisplayText.HudStatus(capture.Status, hud.Text.Language), -1, ref rect, 0x0024); // single line, vertical centre
                SelectObject(dc, old); DeleteObject(font);
            }
            finally { EndPaint(hwnd, ref paint); }
            return 0;
        }
        if (message == 0x0010) { PostQuitMessage(0); return 0; }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    internal static (int X, int Y) Position(HudPreferences p, int left, int top, int right, int bottom)
    {
        var x = left + (p.Anchor == HudAnchor.TopCenter ? (right - left - BadgeWidth) / 2 : 0) + p.OffsetX;
        return (Math.Clamp(x, left, Math.Max(left, right - BadgeWidth)),
            Math.Clamp(top + p.OffsetY, top, Math.Max(top, bottom - BadgeHeight)));
    }

    internal static bool CoversScreen(int left, int top, int right, int bottom, int screenLeft, int screenTop, int screenRight, int screenBottom) =>
        left <= screenLeft + 2 && top <= screenTop + 2 && right >= screenRight - 2 && bottom >= screenBottom - 2;

    private nint ResolveGameWindow()
    {
        var captured = Capture.Status.GameWindow;
        if (captured != 0 && IsWindow(captured)) return captured;
        if (lastGameWindow != 0 && IsWindow(lastGameWindow)) return lastGameWindow;
        if (DateTime.UtcNow < nextWindowSearch) return 0;
        nextWindowSearch = DateTime.UtcNow.AddSeconds(1);
        // The badge must also be visible before telemetry connects (or when SDK decoding fails).
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Le Mans Ultimate"))
        {
            using (process)
            {
                try { if (process.MainWindowHandle != 0) return lastGameWindow = process.MainWindowHandle; }
                catch (InvalidOperationException) { }
            }
        }
        return 0;
    }

    public void Dispose()
    {
        Thread? worker;
        lock (lifecycle)
        {
            if (!disposed)
            {
                disposed = true;
                if (subscribedToLanguage)
                {
                    Text.Changed -= LanguageChanged;
                    subscribedToLanguage = false;
                }
            }
            worker = thread;
        }
        if (worker is null)
        {
            messageLoopReady.Set();
            stopped.Set();
            return;
        }
        Volatile.Write(ref stopRequested, 1);
        if (worker == Thread.CurrentThread)
        {
            // Never wait for our own exit; the message loop will observe the quit request.
            RequestStop();
            return;
        }
        if (!messageLoopReady.Wait(TimeSpan.FromSeconds(2)))
        {
            // The thread may still reach readiness; stopRequested will quit it there. Record the
            // missed handshake instead of claiming the HUD stopped.
            RecordFailure("The telemetry HUD message loop did not become ready; stop was not confirmed.", warning: true);
        }
        if (!stopped.IsSet)
        {
            RequestStop();
            if (!stopped.Wait(TimeSpan.FromSeconds(2)))
            {
                RecordFailure("The telemetry HUD did not stop within 2 seconds.", warning: true);
                return;
            }
        }
        worker.Join(TimeSpan.Zero);
    }

    private bool RequestStop()
    {
        var id = Volatile.Read(ref threadId);
        return id != 0 && PostThreadMessage(id, 0x0012, 0, 0);
    }

    private void RecordFailure(string message, Exception? exception = null, bool warning = false)
    {
        Interlocked.CompareExchange(ref error, message, null);
        if (exception is not null) _logger.LogError(exception, "Telemetry HUD: {Message}", message);
        else if (warning) _logger.LogWarning("Telemetry HUD: {Message}", message);
        else _logger.LogError("Telemetry HUD: {Message}", message);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WndProc(nint h, uint m, nint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Size, Style; public WndProc Proc; public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background; public string? MenuName, ClassName; public nint SmallIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public Rect Bounds, WorkArea; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct PaintStruct
    { public nint Dc; public int Erase; public Rect Paint; public int Restore, Update; public fixed byte Reserved[32]; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public nint Hwnd; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint h);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern nuint SetTimer(nint h, nuint id, uint ms, nint callback);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMessage(out Message m, nint h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DispatchMessage(ref Message m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint h, uint m, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, nint w, nint l);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint h);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint h, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint h, int command);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint h, nint rect, bool erase);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint h, out PaintStruct paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint h, ref PaintStruct paint);
    [DllImport("user32.dll")] private static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateFont(int height, int width, int angle, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint output, uint clip, uint quality, uint family, string face);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(nint dc, string text, int count, ref Rect rect, uint format);
}
