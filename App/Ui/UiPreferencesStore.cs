using System.Text.Json;
using System.Text.Json.Serialization;

namespace LMUPowerPack.Ui;

/// <summary>Persisted UI-only preferences. Never read or written by LMU settings or career data.</summary>
public sealed record UiPreferences(
    int Version = UiPreferencesStore.CurrentVersion,
    UiLanguage Language = UiLanguage.English,
    bool LmuVr = false,
    bool? ErrorReporting = null);

/// <summary>
/// Durable store for UI-only preferences (<c>ui-preferences.json</c>), kept beside but independent
/// of <see cref="LMUPowerPack.Persistence.LmuSettingsStore"/>. Uses the same directory selection as
/// the HUD/settings stores and an atomic whole-document replace: temp file, flush, move. Corrupt
/// files fall back to English and are reported through <see cref="LoadError"/>; they are never
/// silently rewritten until the user actually saves a language.
/// </summary>
public sealed class UiPreferencesStore
{
    public const int CurrentVersion = 1;
    public const string DefaultFileName = "ui-preferences.json";

    private const int MaxFileBytes = 4096;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<UiLanguage>(allowIntegerValues: false) }
    };

    private readonly object gate = new();

    public string FilePath { get; }

    /// <summary>
    /// Raw diagnostic detail when an existing preference file could not be used; English is active.
    /// Display it through <see cref="DescribeLoadError"/> so the surrounding message follows the
    /// current UI language without discarding the original exception text.
    /// </summary>
    public string? LoadError { get; private set; }

    /// <summary>Language-aware load-error message; <see cref="LoadError"/> is always preserved verbatim.</summary>
    public string? DescribeLoadError(UiLanguage language) => LoadError is null ? null :
        language == UiLanguage.Chinese
            ? "已改用英语，因为无法读取 UI 偏好。原文件已保留。详情：" + LoadError
            : "English is used because UI preferences could not be read. The original file was preserved. " + LoadError;

    /// <summary>Last successfully loaded or saved language; English when no file exists.</summary>
    public UiLanguage CurrentLanguage { get; private set; } = UiLanguage.English;
    public bool LmuVr { get; private set; }
    /// <summary>Null until a choice is made. Only an explicit true authorizes reporting.</summary>
    public bool? ErrorReporting { get; private set; }

    public UiPreferencesStore(string? root = null)
    {
        FilePath = Path.Combine(root ?? DefaultRoot(), DefaultFileName);
        Load();
    }

    private static string DefaultRoot()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "LMUPowerPack");
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            if (new FileInfo(FilePath).Length > MaxFileBytes)
                throw new InvalidDataException("UI preferences file is too large.");
            var saved = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(FilePath), Json)
                ?? throw new InvalidDataException("UI preferences are empty.");
            Validate(saved);
            CurrentLanguage = saved.Language;
            LmuVr = saved.LmuVr;
            ErrorReporting = saved.ErrorReporting;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or JsonException or ArgumentException or NotSupportedException)
        {
            LoadError = ex.Message;
        }
    }

    /// <summary>Atomically writes the language. Throws on failure; the previous file remains intact.</summary>
    public void Save(UiLanguage language) => SavePreferences(language, null);

    public void SaveLmuVr(bool vr) => SavePreferences(null, vr);

    public void SaveErrorReporting(bool enabled) => SavePreferences(null, null, enabled);

    private void SavePreferences(UiLanguage? language, bool? vr, bool? errorReporting = null)
    {
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        lock (gate)
        {
            var preferences = new UiPreferences(CurrentVersion, language ?? CurrentLanguage, vr ?? LmuVr,
                errorReporting ?? ErrorReporting);
            Validate(preferences);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                // A unique temp name plus replace keeps a concurrently running instance from ever
                // observing a partially written preference document.
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, preferences, Json);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, FilePath, true);
                CurrentLanguage = preferences.Language;
                LmuVr = preferences.LmuVr;
                ErrorReporting = preferences.ErrorReporting;
                LoadError = null;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
            }
        }
    }

    private static void Validate(UiPreferences preferences)
    {
        if (preferences.Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported UI preferences version {preferences.Version}.");
        if (!Enum.IsDefined(preferences.Language))
            throw new InvalidDataException($"Unsupported UI language value {(int)preferences.Language}.");
    }
}
