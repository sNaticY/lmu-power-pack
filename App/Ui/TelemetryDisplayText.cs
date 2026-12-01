using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Ui;

/// <summary>
/// Presentation-only text for telemetry facts. Capture statuses and recording reasons are still
/// produced and persisted unchanged; this helper maps only exactly known messages between the
/// source language and the selected UI language. Unknown diagnostics and exception text are
/// returned verbatim.
/// </summary>
public static class TelemetryDisplayText
{
    private const string InterruptedPrefixChinese = "POWERPACK · 记录中断：";
    private const string InterruptedPrefixEnglish = "POWERPACK · Recording interrupted: ";

    private static readonly Dictionary<string, string> HudChineseToEnglish = new(StringComparer.Ordinal)
    {
        ["POWERPACK · 未连接"] = "POWERPACK · Not connected",
        ["POWERPACK · 遥测接口未验证"] = "POWERPACK · Telemetry unavailable",
        ["POWERPACK · 已连接，等待比赛"] = "POWERPACK · Waiting for session",
        ["POWERPACK · 已连接，等待本场绑定"] = "POWERPACK · Waiting for session binding",
        ["POWERPACK · 记录中断"] = "POWERPACK · Recording interrupted",
        ["POWERPACK · 记录中断：驾驶数据未更新"] = "POWERPACK · Recording interrupted: stale data",
        ["POWERPACK · 记录中断，未确认本场绑定"] = "POWERPACK · Recording interrupted: unbound",
        ["POWERPACK · 本场记录已结束"] = "POWERPACK · Session recording ended",
        ["POWERPACK · 本场比赛记录中"] = "POWERPACK · Recording session",
        ["POWERPACK · 已连接，等待玩家数据"] = "POWERPACK · Waiting for player data"
    };

    private static readonly Dictionary<string, string> HudEnglishToChinese = new(StringComparer.Ordinal)
    {
        ["POWERPACK · Not connected"] = "POWERPACK · 未连接",
        ["POWERPACK · Telemetry unavailable"] = "POWERPACK · 遥测接口未验证",
        ["POWERPACK · Waiting for session"] = "POWERPACK · 已连接，等待比赛",
        ["POWERPACK · Waiting for session binding"] = "POWERPACK · 已连接，等待本场绑定",
        ["POWERPACK · Recording interrupted"] = "POWERPACK · 记录中断",
        ["POWERPACK · Recording interrupted: stale data"] = "POWERPACK · 记录中断：驾驶数据未更新",
        ["POWERPACK · Recording interrupted: unbound"] = "POWERPACK · 记录中断，未确认本场绑定",
        ["POWERPACK · Session recording ended"] = "POWERPACK · 本场记录已结束",
        ["POWERPACK · Recording session"] = "POWERPACK · 本场比赛记录中",
        ["POWERPACK · Waiting for player data"] = "POWERPACK · 已连接，等待玩家数据"
    };

    private static readonly Dictionary<string, string> ReasonEnglishToChinese = new(StringComparer.Ordinal)
    {
        ["Shared-memory frames stopped for more than two seconds."] = "共享内存帧停止超过两秒。",
        ["Telemetry connection interrupted."] = "遥测连接已中断。",
        ["Driving simulation timestamps stopped advancing."] = "驾驶模拟时间戳停止更新。",
        ["Sampling gap exceeded 500 ms."] = "采样间断超过 500 毫秒。",
        ["Current attempt identity is no longer confirmed."] = "当前尝试身份不再确认。",
        ["Binding lost."] = "绑定已丢失。",
        ["Attempt changed."] = "尝试已更改。",
        ["Native session ended."] = "原生节次已结束。",
        ["Native session boundary."] = "原生节次边界。",
        ["Additional segment after a recording interruption; not complete-session evidence."] = "记录中断后的附加片段；不能作为完整节次证据。",
        ["Player driving telemetry is missing or stale."] = "玩家驾驶遥测缺失或已过期。",
        ["Recorder stopped before a confirmed session end."] = "录制器在确认节次结束前停止。"
    };

    private static readonly Dictionary<string, string> ReasonChineseToEnglish = new(StringComparer.Ordinal)
    {
        ["共享内存帧停止超过两秒。"] = "Shared-memory frames stopped for more than two seconds.",
        ["遥测连接已中断。"] = "Telemetry connection interrupted.",
        ["驾驶模拟时间戳停止更新。"] = "Driving simulation timestamps stopped advancing.",
        ["采样间断超过 500 毫秒。"] = "Sampling gap exceeded 500 ms.",
        ["当前尝试身份不再确认。"] = "Current attempt identity is no longer confirmed.",
        ["绑定已丢失。"] = "Binding lost.",
        ["尝试已更改。"] = "Attempt changed.",
        ["原生节次已结束。"] = "Native session ended.",
        ["原生节次边界。"] = "Native session boundary.",
        ["记录中断后的附加片段；不能作为完整节次证据。"] = "Additional segment after a recording interruption; not complete-session evidence.",
        ["玩家驾驶遥测缺失或已过期。"] = "Player driving telemetry is missing or stale.",
        ["录制器在确认节次结束前停止。"] = "Recorder stopped before a confirmed session end."
    };

    /// <summary>Renders the HUD status message in the selected language without changing the capture status.</summary>
    public static string HudStatus(TelemetryStatus status, UiLanguage language)
    {
        ArgumentNullException.ThrowIfNull(status);
        return HudStatus(status.Message, language);
    }

    public static string HudStatus(string? message, UiLanguage language)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        if (language == UiLanguage.Chinese)
        {
            if (HudEnglishToChinese.TryGetValue(message, out var known)) return known;
            return message.StartsWith(InterruptedPrefixEnglish, StringComparison.Ordinal)
                ? InterruptedPrefixChinese + message[InterruptedPrefixEnglish.Length..]
                : message;
        }

        if (HudChineseToEnglish.TryGetValue(message, out var translated)) return translated;
        return message.StartsWith(InterruptedPrefixChinese, StringComparison.Ordinal)
            ? InterruptedPrefixEnglish + message[InterruptedPrefixChinese.Length..]
            : message;
    }

    /// <summary>Renders a known recording gap/close reason; unknown diagnostics stay unchanged.</summary>
    public static string SummaryReason(string? reason, UiLanguage language)
    {
        if (string.IsNullOrEmpty(reason)) return string.Empty;
        var translations = language == UiLanguage.Chinese ? ReasonEnglishToChinese : ReasonChineseToEnglish;
        return translations.TryGetValue(reason, out var known) ? known : reason;
    }
}
