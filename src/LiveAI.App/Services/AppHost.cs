using LiveAI.Core;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Localization;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.App.Services;

/// <summary>
/// The app's long-lived services. Everything platform-specific comes in through
/// <see cref="PlatformServices"/>, so a macOS or Linux head only needs its own implementation.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    public AppHost(PlatformServices platform, SettingsStore store)
    {
        Platform = platform;
        Store = store;
        Localizer.Instance.SetLanguage(Settings.Language);
        Chat = CreateBackend(Settings.DefaultProvider);
        RefreshChatSettings();
        Voice = new LocalVoice(null, platform.Audio);
        ApplyVoiceSettings();
        Dictation = new LocalDictation(platform.Microphone, _speechRecognizer);
    }

    private readonly LocalSpeechRecognizer _speechRecognizer = new();

    /// <summary>Hold-to-talk recognized on this PC.</summary>
    public LocalDictation Dictation { get; }

    /// <summary>Whether speech is recognized on this PC rather than by the chat site.</summary>
    public bool UsesLocalRecording => Chat is ILocalChatBackend || Settings.RecordingBackend == "sherpa";

    /// <summary>The download source: the chosen one, or ModelScope for Chinese and Hugging Face otherwise.</summary>
    public string SpeechDownloadSource => Settings.SttDownloadSource.Length > 0
        ? Settings.SttDownloadSource
        : SpeechModelSource.Default(Localizer.Instance.Language);

    /// <summary>The model download in progress, kept here so it continues when Settings closes.</summary>
    public SpeechModelDownload SpeechDownload { get; } = new();
    public SpeechModelDownload KokoroDownload { get; } = new();

    /// <summary>Load the speech model in the background so the first dictation is quick.</summary>
    public void PreloadSpeech()
    {
        if (UsesLocalRecording) Dictation.Preload(Settings.SttModel);
    }

    public PlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public AppSettings Settings => Store.Settings;
    public IChatBackend Chat { get; private set; }
    public event Action<IChatBackend>? ChatChanged;
    private readonly SemaphoreSlim _switch = new(1);
    private bool _closing;

    private IChatBackend CreateBackend(string providerId) => providerId switch
    {
        CodexAppServerBackend.Id => CreateCodex(),
        ClaudeCodeBackend.Id => CreateClaudeCode(),
        _ => new ChatBrowser(CreateBrowserOptions() with { DefaultProviderId = providerId })
            { UsesLocalVoice = _ => UsesLocalVoice }
    };

    /// <summary>Codex reopens the chat that was open when LiveAI last closed.</summary>
    private CodexAppServerBackend CreateCodex()
    {
        var codex = new CodexAppServerBackend(Platform.Desktop.FindBundledCodex) { RestoreChat = Settings.CodexChat };
        codex.ChatOpened += threadId => { if (Settings.CodexChat != threadId) Store.Update(s => s.CodexChat = threadId); };
        return codex;
    }

    private ClaudeCodeBackend CreateClaudeCode()
    {
        var claude = new ClaudeCodeBackend { RestoreChat = Settings.ClaudeCodeChat };
        claude.ChatOpened += id => { if (Settings.ClaudeCodeChat != id) Store.Update(s => s.ClaudeCodeChat = id); };
        return claude;
    }

    // Only websites share a backend.
    private static string BackendKind(string providerId) =>
        providerId is CodexAppServerBackend.Id or ClaudeCodeBackend.Id ? providerId : "browser";

    private static string BackendKind(IChatBackend chat) =>
        chat is ILocalChatBackend local ? local.ProviderId : "browser";

    public void RefreshChatSettings()
    {
        if (Chat is ChatBrowser browser) browser.Reconfigure(CreateBrowserOptions());
        if (Chat is ILocalChatBackend app) app.OpeningPrompt = Settings.Prompts[Localizer.Instance.Language].Selected;
    }

    public LocalVoice Voice { get; }

    private ISpeechSynthesizer? _reader;
    public string PlayingBackend => Settings.EffectivePlayingBackend(Platform.SystemVoices.Count > 0);
    public ISystemVoice? WindowsVoice => Platform.SystemVoices.FirstOrDefault(v => v.Id == Settings.WindowsVoiceId)
        ?? Platform.SystemVoices.FirstOrDefault();

    public bool UsesLocalVoice => PlayingBackend switch
    {
        "windows" => true,
        "sherpa" => SpeechModels.IsInstalled(KokoroSpeech.Model),
        "audiocpp" => AudioCppInstallation.FindServer(Settings.AudiocppInstallation) is not null && File.Exists(Settings.AudiocppModelPath),
        _ => false,
    };

    public void ApplyVoiceSettings()
    {
        var previous = _reader;
        _reader = PlayingBackend switch
        {
            "windows" => WindowsVoice,
            "sherpa" => previous as KokoroSpeech ?? new KokoroSpeech(),
            "audiocpp" => previous as AudioCppSpeechServer ?? new AudioCppSpeechServer { ServerStarted = Platform.Desktop.EndWithApp },
            _ => null,
        };
        if (_reader is KokoroSpeech kokoro) kokoro.Speaker = Settings.KokoroSpeaker;
        if (_reader is AudioCppSpeechServer server) server.Configure(CreateAudioSettings());
        Voice.SetSynthesizer(_reader);
        // Releasing a GPU server or an in-flight native model can take a few seconds.
        if (previous != _reader && previous is IDisposable retired) _ = Task.Run(retired.Dispose);
    }

    private BrowserOptions CreateBrowserOptions()
    {
        var browsers = Platform.Desktop.FindBrowsers();
        var prompt = Settings.Prompts[Localizer.Instance.Language].Selected;
        var channels = browsers.Count > 0 ? browsers.Select(b => b.Channel).ToList() : ["chrome", "msedge"];
        return new BrowserOptions(Settings.BrowserHeadless, Settings.DefaultProvider, channels,
            prompt.Text, new Dictionary<string, ModelChoice>(Settings.ChatModels),
            // Only the real settings folder inherits Live GPT's sign-ins, not a --config-dir test folder.
            ImportLegacyProfile: AppPaths.ConfigDirectory == AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName),
            OpeningPromptName: prompt.Name);
    }

    public async Task OpenChatAsync(string providerId, bool switchOnly = false)
    {
        await _switch.WaitAsync();
        try
        {
            if (_closing) return;
            if (BackendKind(providerId) != BackendKind(Chat))
            {
                var previous = Chat;
                Chat = CreateBackend(providerId);
                RefreshChatSettings();
                ChatChanged?.Invoke(Chat);
                await previous.DisposeAsync();
                if (_closing) return;
                Chat.Start();
                PreloadSpeech();
                return;
            }
            RefreshChatSettings();
            if (!switchOnly) Chat.OpenChat(providerId);
        }
        finally { _switch.Release(); }
    }

    public AudioCppSettings CreateAudioSettings() => new(Settings.AudiocppInstallation, Settings.AudiocppModelPath,
        Settings.AudiocppGpuIndex, Settings.AudiocppRefAudioPath, Settings.AudiocppPromptText, Settings.AudiocppSeed);

    /// <summary>Apply settings that services read once: browser, voice and shortcuts.</summary>
    public void ApplySettings()
    {
        Localizer.Instance.SetLanguage(Settings.Language);
        RefreshChatSettings();
        ApplyVoiceSettings();
        Platform.Hotkeys.SetBindings(HotkeyBindings());
        if (UsesLocalVoice) Voice.Preload();
        PreloadSpeech();
    }

    public IReadOnlyDictionary<HotkeyAction, string> HotkeyBindings() => new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.HoldWithScreenshot] = Settings.HotkeyHold,
        [HotkeyAction.HoldWithoutScreenshot] = Settings.HotkeyHoldWithoutScreenshot,
        [HotkeyAction.AddScreenshot] = Settings.HotkeyAddScreenshot,
    };

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        await _switch.WaitAsync();
        Platform.Hotkeys.Stop();
        Voice.Dispose();
        KokoroDownload.Cancel();
        (_reader as IDisposable)?.Dispose();
        _speechRecognizer.Dispose();
        Store.SaveNow();
        try { await Chat.DisposeAsync(); }
        finally { _switch.Release(); }
    }
}
