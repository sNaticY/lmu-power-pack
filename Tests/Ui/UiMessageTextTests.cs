using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Ui;
using Xunit;

namespace LMUPowerPack.Tests.Ui;

public sealed class UiMessageTextTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "opencode", "ui-message-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Cached_source_message_switches_language_when_displayed()
    {
        var text = new UiText(new UiPreferencesStore(root));
        const string source = "Wait for the current app operation to finish, then click Continue weekend.";

        Assert.Equal(source, UiMessageText.Translate(source, text.Language));

        text.SetLanguage(UiLanguage.Chinese);

        // The cached source message still renders verbatim in English.
        Assert.Equal(source, UiMessageText.Translate(source, UiLanguage.English));
        Assert.Equal("请等待当前应用操作完成，然后点击继续赛事周末。", UiMessageText.Translate(source, text.Language));

        // Text that is already Chinese is not matched again on the next render.
        Assert.Equal("请等待当前应用操作完成，然后点击继续赛事周末。",
            UiMessageText.Translate("请等待当前应用操作完成，然后点击继续赛事周末。", text.Language));
    }

    [Fact]
    public void Unknown_messages_user_text_and_paths_are_preserved()
    {
        const string custom = "我的自定义存档 — keep 100%";
        const string path = @"C:\Users\Snatic\Documents\LMU\Race1.sav";

        Assert.Equal(custom, UiMessageText.Translate(custom, UiLanguage.English));
        Assert.Equal(custom, UiMessageText.Translate(custom, UiLanguage.Chinese));
        Assert.Equal(path, UiMessageText.Translate(path, UiLanguage.Chinese));
        Assert.Equal("", UiMessageText.Translate(null, UiLanguage.Chinese));
    }

    [Fact]
    public void Known_prefix_or_template_keeps_the_dynamic_remainder_untouched()
    {
        const string path = @"C:\Users\Snatic\Documents\LMU\Race1.sav";

        var failure = "Practice failed; game state may have changed. " + path;
        Assert.Equal("练习失败；游戏状态可能已改变。" + path, UiMessageText.Translate(failure, UiLanguage.Chinese));

        const string saveName = "my save 100%.sav";
        Assert.Equal("唯一匹配的会话中存档 " + saveName,
            UiMessageText.Translate("unique eligible mid-session save " + saveName, UiLanguage.Chinese));

        Assert.Equal("3 个符合条件的中途存档",
            UiMessageText.Translate("3 eligible mid-session saves", UiLanguage.Chinese));

        var draftError = "Could not save this draft (CorruptFile). Access denied. No success was recorded. Check the local storage file: " + path;
        Assert.Equal("无法保存此草稿（CorruptFile）。Access denied. 未记录成功。请检查本地存储文件：" + path,
            UiMessageText.Translate(draftError, UiLanguage.Chinese));
    }

    [Fact]
    public void Status_labels_translate_for_display_without_changing_stored_values()
    {
        Assert.Equal("FinalDnf", OfficialSaveDecisionKind.FinalDnf.ToString());
        Assert.Equal("最终 DNF", UiMessageText.SaveDecisionLabel(OfficialSaveDecisionKind.FinalDnf, UiLanguage.Chinese));
        Assert.Equal("SaveProgress", UiMessageText.SaveDecisionLabel(OfficialSaveDecisionKind.SaveProgress, UiLanguage.English));
        Assert.Equal("无", UiMessageText.SaveDecisionLabel(null, UiLanguage.Chinese));
        Assert.Equal("未检查", UiMessageText.SaveOutcomeLabel(null, UiLanguage.Chinese));
        Assert.Equal("Ambiguous", UiMessageText.SaveOutcomeLabel("Ambiguous", UiLanguage.English));
        Assert.Equal("正常完赛", UiMessageText.FinishStatusLabel("Finished Normally", UiLanguage.Chinese));
        Assert.Equal("DNF", UiMessageText.FinishStatusLabel("DNF", UiLanguage.Chinese));
    }

    [Fact]
    public void Cached_session_blocked_source_text_translates_when_shown_after_language_switch()
    {
        const string noOwnedGt3 = "Choose an owned GT3 from this event's season using GT3 CAR above.";

        // The field/dialog caches this source string; only rendering translates it.
        Assert.Equal(noOwnedGt3, UiMessageText.Translate(noOwnedGt3, UiLanguage.English));
        Assert.Equal("请在上方的 GT3 赛车菜单中选择本赛事赛季中已拥有的车型。",
            UiMessageText.Translate(noOwnedGt3, UiLanguage.Chinese));

        Assert.Equal("启动 LMU 以开始节次。", UiMessageText.Translate("Start LMU to begin a session.", UiLanguage.Chinese));
        Assert.Equal("系列赛锁定的 GT3 不在本赛季的 LMU 车库中。",
            UiMessageText.Translate("The series' locked GT3 is not available in this season's LMU garage.", UiLanguage.Chinese));
        Assert.Equal("未选择正式生涯。", UiMessageText.Translate("No formal career is selected.", UiLanguage.Chinese));
        Assert.Equal("本赛事周末的成绩已记录。打开成绩页面并点击「结算成绩」。",
            UiMessageText.Translate("This weekend's results are recorded. Open Results and select Settle results.", UiLanguage.Chinese));

        // Availability label sources are prepared for display-time translation.
        Assert.Equal("正在刷新 LMU 目录…", UiMessageText.Translate("Refreshing LMU catalog…", UiLanguage.Chinese));
        Assert.Equal("LMU 目录已刷新", UiMessageText.Translate("LMU catalog refreshed", UiLanguage.Chinese));
        Assert.Equal("LMU 可用性未经验证", UiMessageText.Translate("LMU availability not verified", UiLanguage.Chinese));
    }

    [Fact]
    public void Ai_source_uses_explicit_display_labels_and_never_rewrites_stored_values()
    {
        Assert.Equal("Manual", UiMessageText.AiSourceLabel("Manual", UiLanguage.English));
        Assert.Equal("手动", UiMessageText.AiSourceLabel("Manual", UiLanguage.Chinese));
        Assert.Equal("Placement", UiMessageText.AiSourceLabel(AiSource.Placement, UiLanguage.English));
        Assert.Equal("定级", UiMessageText.AiSourceLabel(AiSource.Placement, UiLanguage.Chinese));

        // Unknown provenance is shown verbatim, and the generic message translator does not
        // translate these source values outside the explicit display helper.
        Assert.Equal("Imported", UiMessageText.AiSourceLabel("Imported", UiLanguage.Chinese));
        Assert.Equal("Manual", UiMessageText.Translate("Manual", UiLanguage.Chinese));
        Assert.Equal("", UiMessageText.AiSourceLabel(null, UiLanguage.Chinese));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
    }
}
