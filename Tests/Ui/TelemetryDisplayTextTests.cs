using LMUPowerPack.Telemetry;
using LMUPowerPack.Ui;
using Xunit;

namespace LMUPowerPack.Tests.Ui;

public sealed class TelemetryDisplayTextTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "opencode", "telemetry-display-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Hud_status_switches_both_ways_with_the_ui_language()
    {
        var text = new UiText(new UiPreferencesStore(root));
        var status = new TelemetryStatus("Recording", "POWERPACK · 本场比赛记录中");

        Assert.Equal("POWERPACK · Recording session", TelemetryDisplayText.HudStatus(status, text.Language));

        text.SetLanguage(UiLanguage.Chinese);
        Assert.Equal("POWERPACK · 本场比赛记录中", TelemetryDisplayText.HudStatus(status, text.Language));

        text.SetLanguage(UiLanguage.English);
        Assert.Equal("POWERPACK · Recording session", TelemetryDisplayText.HudStatus(status, text.Language));

        // The helper is also safe when an already translated status reaches the drawing layer.
        var englishStatus = new TelemetryStatus("Recording", "POWERPACK · Recording session");
        Assert.Equal("POWERPACK · 本场比赛记录中", TelemetryDisplayText.HudStatus(englishStatus, UiLanguage.Chinese));

        Assert.Equal("POWERPACK · Not connected", TelemetryDisplayText.HudStatus(TelemetryStatus.Disconnected, UiLanguage.English));
        Assert.Equal("POWERPACK · 未连接", TelemetryDisplayText.HudStatus(TelemetryStatus.Disconnected, UiLanguage.Chinese));
        Assert.Equal("POWERPACK · Telemetry unavailable", TelemetryDisplayText.HudStatus("POWERPACK · 遥测接口未验证", UiLanguage.English));
        Assert.Equal("POWERPACK · Waiting for session", TelemetryDisplayText.HudStatus("POWERPACK · 已连接，等待比赛", UiLanguage.English));
        Assert.Equal("POWERPACK · Waiting for session binding", TelemetryDisplayText.HudStatus("POWERPACK · 已连接，等待本场绑定", UiLanguage.English));
        Assert.Equal("POWERPACK · 已连接，等待本场绑定", TelemetryDisplayText.HudStatus("POWERPACK · Waiting for session binding", UiLanguage.Chinese));
        Assert.Equal("POWERPACK · Recording interrupted: stale data", TelemetryDisplayText.HudStatus("POWERPACK · 记录中断：驾驶数据未更新", UiLanguage.English));
        Assert.Equal("POWERPACK · Recording interrupted: unbound", TelemetryDisplayText.HudStatus("POWERPACK · 记录中断，未确认本场绑定", UiLanguage.English));
        Assert.Equal("POWERPACK · Session recording ended", TelemetryDisplayText.HudStatus("POWERPACK · 本场记录已结束", UiLanguage.English));
        Assert.Equal("POWERPACK · Waiting for player data", TelemetryDisplayText.HudStatus("POWERPACK · 已连接，等待玩家数据", UiLanguage.English));
    }

    [Fact]
    public void Known_recording_reasons_switch_both_ways()
    {
        const string english = "Sampling gap exceeded 500 ms.";
        const string chinese = "采样间断超过 500 毫秒。";

        Assert.Equal(chinese, TelemetryDisplayText.SummaryReason(english, UiLanguage.Chinese));
        Assert.Equal(english, TelemetryDisplayText.SummaryReason(english, UiLanguage.English));
        Assert.Equal(english, TelemetryDisplayText.SummaryReason(chinese, UiLanguage.English));
        Assert.Equal(chinese, TelemetryDisplayText.SummaryReason(chinese, UiLanguage.Chinese));
    }

    [Fact]
    public void Unknown_diagnostics_are_preserved()
    {
        const string unknownHud = "POWERPACK · 记录中断：device reported 0x80070005";
        Assert.Equal("POWERPACK · Recording interrupted: device reported 0x80070005",
            TelemetryDisplayText.HudStatus(new TelemetryStatus("Interrupted", unknownHud), UiLanguage.English));
        Assert.Equal(unknownHud, TelemetryDisplayText.HudStatus(unknownHud, UiLanguage.Chinese));

        const string untouchedHud = "POWERPACK · Custom diagnostic 100%";
        Assert.Equal(untouchedHud, TelemetryDisplayText.HudStatus(untouchedHud, UiLanguage.Chinese));
        Assert.Equal(untouchedHud, TelemetryDisplayText.HudStatus(untouchedHud, UiLanguage.English));

        const string custom = "Custom capture 100%: C:\\Evidence\\frames.jsonl";
        Assert.Equal(custom, TelemetryDisplayText.SummaryReason(custom, UiLanguage.English));
        Assert.Equal(custom, TelemetryDisplayText.SummaryReason(custom, UiLanguage.Chinese));
    }

    [Fact]
    public void Known_interrupted_prefix_keeps_the_dynamic_diagnostic_verbatim()
    {
        const string chinese = "POWERPACK · 记录中断：0x80070005 at C:\\Evidence";
        const string english = "POWERPACK · Recording interrupted: 0x80070005 at C:\\Evidence";

        Assert.Equal(english, TelemetryDisplayText.HudStatus(chinese, UiLanguage.English));
        Assert.Equal(chinese, TelemetryDisplayText.HudStatus(english, UiLanguage.Chinese));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
    }
}
