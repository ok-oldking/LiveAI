using System.Text.Json;
using System.Text.Json.Serialization;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Configuration;

public sealed class ModelChoice
{
    public string ModelId { get; set; } = "";
    public string ThinkingId { get; set; } = "";
}

/// <summary>
/// User settings. Keys match the Python app's config.json so its settings import unchanged.
/// </summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    /// <summary>"" follows the system, otherwise "en" or "zh".</summary>
    public string Language { get; set; } = "";

    public string HotkeyHold { get; set; } = "Right Alt";
    public string HotkeyHoldWithoutScreenshot { get; set; } = "Right Ctrl";
    public string HotkeyAddScreenshot { get; set; } = "Right Shift";

    public bool AutoHide { get; set; }
    public string CaptureSource { get; set; } = "";
    public bool CaptureCursor { get; set; } = true;

    public string ChatWindow { get; set; } = "";
    public string ChatDestination { get; set; } = "";
    public string ChatDestinationTitle { get; set; } = "";
    public Dictionary<string, ModelChoice> ChatModels { get; set; } = new();
    public string DefaultProvider { get; set; } = "chatgpt";

    /// <summary>"persistent" (LiveAI's own browser profile) or "existing" (the user's browser over CDP).</summary>
    public string BrowserMode { get; set; } = "persistent";
    public bool BrowserHeadless { get; set; }
    public string BrowserProfile { get; set; } = "";
    public bool SetupCompleted { get; set; }

    public List<int> WindowGeometry { get; set; } = new();
    public bool WindowLocked { get; set; }
    public int SubtitleRows { get; set; } = 4;

    public string PetPath { get; set; } = "";
    /// <summary>"always", "never" or "timed".</summary>
    public string PetIdleMode { get; set; } = "always";
    public int PetIdleSeconds { get; set; } = 10;

    /// <summary>"web" (the chat site's dictation) or "sherpa" (local, not yet ported).</summary>
    public string RecordingBackend { get; set; } = "web";
    /// <summary>"web" (the chat site's Read aloud) or "audiocpp".</summary>
    public string PlayingBackend { get; set; } = "web";

    public string SttLanguage { get; set; } = "zh";
    public string SttModel { get; set; } = "zh_zipformer_ctc_int8_2025_07_03";
    public string SttInputDevice { get; set; } = "";

    public string AudiocppInstallation { get; set; } = "";
    public string AudiocppModelPath { get; set; } = "";
    public int AudiocppGpuIndex { get; set; }
    public string AudiocppRefAudioPath { get; set; } = "";
    public string AudiocppPromptText { get; set; } = "";
    public long AudiocppSeed { get; set; } = -1;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>Replace out-of-range values with defaults, as the Python app did.</summary>
    public void Normalize()
    {
        var d = new AppSettings();
        if (Language is not ("" or "en" or "zh")) Language = d.Language;
        if (PetIdleMode is not ("always" or "never" or "timed")) PetIdleMode = d.PetIdleMode;
        if (PetIdleSeconds is < 1 or > 3600) PetIdleSeconds = d.PetIdleSeconds;
        if (SubtitleRows is < 2 or > 10) SubtitleRows = d.SubtitleRows;
        if (AudiocppGpuIndex < 0) AudiocppGpuIndex = 0;
        if (AudiocppSeed is < -1 or > int.MaxValue) AudiocppSeed = -1;
        if (BrowserMode is not ("persistent" or "existing")) BrowserMode = d.BrowserMode;
        if (RecordingBackend is not ("web" or "sherpa")) RecordingBackend = d.RecordingBackend;
        if (PlayingBackend is not ("web" or "audiocpp")) PlayingBackend = d.PlayingBackend;
        if (DefaultProvider is not ("chatgpt" or "gemini")) DefaultProvider = d.DefaultProvider;
        if (BrowserProfile.IndexOfAny(['/', '\\', '\0']) >= 0 || BrowserProfile is "." or "..") BrowserProfile = "";
        if (WindowGeometry.Count is not (0 or 4)) WindowGeometry = new();
        HotkeyHold ??= ""; HotkeyHoldWithoutScreenshot ??= ""; HotkeyAddScreenshot ??= "";
        ChatModels ??= new();
        Unknown = null;
    }
}

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON; saves are debounced and atomic.</summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private Timer? _saveTimer;

    public AppSettings Settings { get; }
    public bool IsFirstRun { get; }
    public event Action? Changed;

    public SettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.ConfigFile;
        var source = File.Exists(_path) ? _path : path is null && File.Exists(AppPaths.LegacyConfigFile) ? AppPaths.LegacyConfigFile : null;
        IsFirstRun = source is null;
        Settings = Read(source) ?? new AppSettings();
        Settings.Normalize();
        if (source == AppPaths.LegacyConfigFile)
        {
            Log.Info($"Imported settings from {source}");
            SaveNow();
        }
    }

    private static AppSettings? Read(string? path)
    {
        if (path is null) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<AppSettings>(stream, JsonOptions);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warning($"Settings at {path} could not be read; using defaults: {error.Message}");
            return null;
        }
    }

    /// <summary>Apply a change and save shortly after, so bursts of edits write once.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (_gate)
        {
            change(Settings);
            Settings.Normalize();
            _saveTimer ??= new Timer(_ => SaveNow());
            _saveTimer.Change(400, Timeout.Infinite);
        }
        Changed?.Invoke();
    }

    public void SaveNow()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(Settings, JsonOptions));
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Error("Unable to save settings", error);
            }
        }
    }
}
