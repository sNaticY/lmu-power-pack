using System.ComponentModel;
using System.Diagnostics;

namespace LMUPowerPack.Lmu;

/// <summary>Read-only compatibility check. Never disables or changes anti-cheat protection.</summary>
internal static class LmuProcessProtection
{
    internal const string ProtectedMessage = "Easy Anti-Cheat was detected in LMU. Automatic weekend loading is unavailable in this protected instance. Close LMU yourself, then use Start LMU in PowerPack for offline career play. Use Steam for online play.";
    internal const string AccessDeniedMessage = "PowerPack cannot access the LMU process. Anti-cheat protection or different privilege levels may be the cause. Close LMU yourself, then use Start LMU in PowerPack for offline career play. Use Steam for online play.";

    internal static string? BlockReason(Process process)
    {
        try
        {
            return process.Modules.Cast<ProcessModule>().Any(module =>
                module.ModuleName.StartsWith("EasyAntiCheat", StringComparison.OrdinalIgnoreCase))
                ? ProtectedMessage : null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return AccessDeniedMessage; }
        catch (InvalidOperationException) { return null; } // Process exited during observation.
    }
}
