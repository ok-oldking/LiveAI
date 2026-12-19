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

    public Dictionary<string, ChatPrompts> Prompts { get; set; } = new()
    {
        ["en"] = ChatPrompts.Create("en"),
        ["zh"] = ChatPrompts.Create("zh"),
    };
    public Dictionary<string, ModelChoice> ChatModels { get; set; } = new();
    public string DefaultProvider { get; set; } = "chatgpt";
    /// <summary>The Codex chat (thread ID) open when LiveAI last closed; reopened at launch.</summary>
    public string CodexChat { get; set; } = "";
    public string ClaudeCodeChat { get; set; } = "";

    public bool BrowserHeadless { get; set; }
    public bool SetupCompleted { get; set; }

    public List<int> WindowGeometry { get; set; } = new();
    public bool WindowLocked { get; set; }
    /// <summary>What the overlay's close button does: "ask", "hide" (to the tray) or "quit".</summary>
    public string CloseAction { get; set; } = "ask";
    /// <summary>The full view's conversation height (DIPs) set with its top edge; 0 fits the content.</summary>
    public int ExpandedReplyHeight { get; set; }

    public string PetPath { get; set; } = "";
    /// <summary>"always", "never" or "timed".</summary>
    public string PetIdleMode { get; set; } = "always";
    public int PetIdleSeconds { get; set; } = 10;

    /// <summary>"sherpa" (recognized on this PC by the shipped sherpa-onnx models) or "web" (the chat site's dictation).</summary>
    public string RecordingBackend { get; set; } = "sherpa";
    /// <summary>Use the installed Windows voices by default, falling back to the site's Read aloud.</summary>
    public string PlayingBackend { get; set; } = "windows";
    public string WindowsVoiceId { get; set; } = "";
    public int KokoroSpeaker { get; set; }

    public string EffectivePlayingBackend(bool hasWindowsVoices) =>
        PlayingBackend == "windows" && !hasWindowsVoices ? "web" : PlayingBackend;

    /// <summary>A key of <see cref="Voice.SpeechModels.All"/>; downloaded in Settings.</summary>
    public string SttModel { get; set; } = Voice.SpeechModels.XAsr;
    /// <summary>Where speech models download from; empty picks by language (ModelScope for Chinese).</summary>
    public string SttDownloadSource { get; set; } = "";
    public string SttInputDevice { get; set; } = "";

    /// <summary>Check GitHub for a newer LiveAI shortly after each start.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Mirror酱 CDK. With one set, updates come from the mirror, which is reachable from China.</summary>
    public string MirrorCdk { get; set; } = "";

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
        if (ExpandedReplyHeight is < 0 or > 10_000) ExpandedReplyHeight = 0;
        if (CloseAction is not ("ask" or "hide" or "quit")) CloseAction = d.CloseAction;
        MirrorCdk = (MirrorCdk ?? "").Trim();
        if (AudiocppGpuIndex < 0) AudiocppGpuIndex = 0;
        if (AudiocppSeed is < -1 or > int.MaxValue) AudiocppSeed = -1;
        if (RecordingBackend is not ("web" or "sherpa")) RecordingBackend = d.RecordingBackend;
        SttModel = Voice.SpeechModels.Migrate(SttModel ?? "");
        if (Voice.SpeechModelSource.All.All(s => s.Key != SttDownloadSource)) SttDownloadSource = "";
        SttInputDevice ??= "";
        if (PlayingBackend is not ("windows" or "sherpa" or "web" or "audiocpp")) PlayingBackend = d.PlayingBackend;
        WindowsVoiceId ??= "";
        if (KokoroSpeaker < 0 || KokoroSpeaker >= Voice.KokoroSpeech.SpeakerCount) KokoroSpeaker = 0;
        // "codex-desktop" was the Codex Desktop window integration, replaced by the app server.
        if (DefaultProvider == "codex-desktop") DefaultProvider = Chat.CodexAppServerBackend.Id;
        if (DefaultProvider is not ("chatgpt" or "gemini" or Chat.CodexAppServerBackend.Id or Chat.ClaudeCodeBackend.Id)) DefaultProvider = d.DefaultProvider;
        CodexChat ??= "";
        ClaudeCodeChat ??= "";
        if (WindowGeometry.Count is not (0 or 4)) WindowGeometry = new();
        HotkeyHold ??= ""; HotkeyHoldWithoutScreenshot ??= ""; HotkeyAddScreenshot ??= "";
        ChatModels ??= new();
        Prompts ??= new();
        foreach (var (language, defaults) in d.Prompts)
        {
            if (!Prompts.TryGetValue(language, out var prompts) || prompts is null)
                Prompts[language] = defaults;
            else prompts.Normalize(language);
        }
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
