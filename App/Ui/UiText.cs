using System.Text.Json;

namespace LMUPowerPack.Ui;

public enum UiLanguage
{
    English,
    Chinese
}

/// <summary>
/// Minimal instance-based localization for the desktop UI. English is the default; the selected
/// language is loaded from and saved to <see cref="UiPreferencesStore"/> independently of LMU
/// settings and career data. Components inject the singleton and render through
/// <see cref="T(string, string, object[])"/>, switching with <see cref="SetLanguage"/> and
/// subscribing to <see cref="Changed"/>.
/// </summary>
public sealed class UiText
{
    private readonly UiPreferencesStore store;
    private volatile UiLanguage language;
    private string? saveErrorDetail;

    public UiText(UiPreferencesStore? store = null)
    {
        this.store = store ?? new UiPreferencesStore();
        language = this.store.CurrentLanguage;
    }

    public UiLanguage Language => language;

    /// <summary>Raised after every <see cref="SetLanguage"/> call, including failed persistence.</summary>
    public event Action? Changed;

    /// <summary>
    /// Non-null when the stored language preference could not be read. Rendered in the current
    /// language on every read; the original diagnostic detail is preserved verbatim.
    /// </summary>
    public string? LoadError => store.DescribeLoadError(language);

    /// <summary>
    /// Non-null when the language preference could not be persisted. Rendered in the current
    /// language on every read; the original exception detail is preserved verbatim.
    /// </summary>
    public string? SaveError => saveErrorDetail is null ? null : T(
        "The language preference could not be saved and applies only until the app closes. {0}",
        "语言偏好无法保存，仅在本次应用关闭前生效。{0}", saveErrorDetail);

    /// <summary>
    /// Selects the text for the current language. With no arguments the selected string is returned
    /// verbatim (so literal braces are safe); with arguments it is applied as a format string.
    /// </summary>
    public string T(string english, string chinese, params object[] args)
    {
        ArgumentNullException.ThrowIfNull(english);
        ArgumentNullException.ThrowIfNull(chinese);
        var selected = language == UiLanguage.Chinese ? chinese : english;
        return args is null || args.Length == 0 ? selected : string.Format(selected, args);
    }

    /// <summary>
    /// Applies the language in memory immediately, persists it, and raises <see cref="Changed"/>.
    /// A save failure is reported through <see cref="SaveError"/> instead of being swallowed; the
    /// in-memory choice remains active for the running session.
    /// </summary>
    public void SetLanguage(UiLanguage language)
    {
        if (!Enum.IsDefined(language))
            throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown UI language.");

        this.language = language;
        try
        {
            store.Save(language);
            saveErrorDetail = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            saveErrorDetail = ex.Message;
        }
        Changed?.Invoke();
    }
}
