using LMUPowerPack.Ui;
using Xunit;

namespace LMUPowerPack.Tests.Ui;

public sealed class UiTextTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "opencode", "ui-text-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void English_is_default_and_selection_formats_only_when_arguments_are_given()
    {
        var text = new UiText(new UiPreferencesStore(root));

        Assert.Equal(UiLanguage.English, text.Language);
        Assert.Equal("Start race", text.T("Start race", "开始比赛"));
        Assert.Equal("3 laps", text.T("{0} laps", "{0} 圈", 3));
        Assert.Equal("{0} laps", text.T("{0} laps", "{0} 圈"));

        text.SetLanguage(UiLanguage.Chinese);
        Assert.Equal("开始比赛", text.T("Start race", "开始比赛"));
        Assert.Equal("3 圈", text.T("{0} laps", "{0} 圈", 3));
    }

    [Fact]
    public void Language_preference_survives_restart_in_its_own_file()
    {
        var text = new UiText(new UiPreferencesStore(root));
        var changes = 0;
        text.Changed += () => changes++;

        text.SetLanguage(UiLanguage.Chinese);

        Assert.Equal(1, changes);
        Assert.Null(text.SaveError);
        Assert.Equal(UiLanguage.Chinese, new UiText(new UiPreferencesStore(root)).Language);
        Assert.True(File.Exists(Path.Combine(root, "ui-preferences.json")));
        Assert.False(File.Exists(Path.Combine(root, "lmu-settings.json")));
    }

    [Fact]
    public void Save_failure_keeps_the_in_memory_language_and_reports_save_error()
    {
        Directory.CreateDirectory(root);
        var blockedRoot = Path.Combine(root, "blocked");
        File.WriteAllText(blockedRoot, "not a directory");
        var text = new UiText(new UiPreferencesStore(blockedRoot));

        text.SetLanguage(UiLanguage.Chinese);

        Assert.Equal(UiLanguage.Chinese, text.Language);
        Assert.Equal("开始比赛", text.T("Start race", "开始比赛"));
        Assert.NotNull(text.SaveError);
    }

    [Fact]
    public void Vr_mode_survives_restart_and_language_changes_preserve_it()
    {
        var store = new UiPreferencesStore(root);
        Assert.False(store.LmuVr);
        store.SaveLmuVr(true);
        store.Save(UiLanguage.Chinese);

        var restarted = new UiPreferencesStore(root);
        Assert.True(restarted.LmuVr);
        Assert.Equal(UiLanguage.Chinese, restarted.CurrentLanguage);
        restarted.SaveLmuVr(false);
        Assert.Equal(UiLanguage.Chinese, new UiPreferencesStore(root).CurrentLanguage);
        Assert.False(new UiPreferencesStore(root).LmuVr);
    }

    [Fact]
    public void Corrupt_preference_file_falls_back_to_english_and_is_reported()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "ui-preferences.json"), "{broken");
        var store = new UiPreferencesStore(root);

        Assert.Equal(UiLanguage.English, store.CurrentLanguage);
        Assert.NotNull(store.LoadError);
        var text = new UiText(store);
        Assert.NotNull(text.LoadError);
        Assert.Null(text.SaveError);

        text.SetLanguage(UiLanguage.Chinese);

        Assert.Null(text.LoadError);
        Assert.Null(text.SaveError);
        Assert.Equal(UiLanguage.Chinese, new UiPreferencesStore(root).CurrentLanguage);
    }

    [Fact]
    public void Load_error_text_is_rendered_in_the_current_language_without_losing_detail()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "ui-preferences.json"), new string('x', 5000));
        var store = new UiPreferencesStore(root);

        Assert.Equal("UI preferences file is too large.", store.LoadError);
        var english = store.DescribeLoadError(UiLanguage.English);
        var chinese = store.DescribeLoadError(UiLanguage.Chinese);
        var text = new UiText(store);

        Assert.NotNull(english);
        Assert.NotNull(chinese);
        Assert.NotNull(text.LoadError);
        Assert.Contains("English is used", english);
        Assert.Contains("English is used", text.LoadError);
        Assert.Contains("无法读取 UI 偏好", chinese);
        Assert.Contains("UI preferences file is too large.", english);
        Assert.Contains("UI preferences file is too large.", chinese);
    }

    [Fact]
    public void Save_error_text_follows_language_changes_and_keeps_exception_detail()
    {
        Directory.CreateDirectory(root);
        var blockedRoot = Path.Combine(root, "blocked");
        File.WriteAllText(blockedRoot, "not a directory");
        var text = new UiText(new UiPreferencesStore(blockedRoot));

        text.SetLanguage(UiLanguage.Chinese);
        var chinese = Assert.IsType<string>(text.SaveError);
        Assert.Contains("语言偏好无法保存", chinese);
        Assert.Contains("blocked", chinese);

        text.SetLanguage(UiLanguage.English);
        var english = Assert.IsType<string>(text.SaveError);
        Assert.Contains("could not be saved", english);
        Assert.Contains("blocked", english);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
    }
}
