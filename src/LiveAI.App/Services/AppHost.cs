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
        SpeechServer = new AudioCppSpeechServer { ServerStarted = platform.Desktop.EndWithApp };
        SpeechServer.Configure(CreateAudioSettings());
        Voice = new LocalVoice(SpeechServer, platform.Audio);
        Dictation = new LocalDictation(platform.Microphone, _speechRecognizer);
    }

    private readonly LocalSpeechRecognizer _speechRecognizer = new();

    /// <summary>Hold-to-talk recognized on this PC.</summary>
    public LocalDictation Dictation { get; }

    /// <summary>Whether speech is recognized on this PC rather than by the chat site.</summary>
    public bool UsesLocalRecording => Chat is DesktopChatBackend ? !Settings.DesktopDictation : Settings.RecordingBackend == "sherpa";

    /// <summary>The download source: the chosen one, or ModelScope for Chinese and Hugging Face otherwise.</summary>
    public string SpeechDownloadSource => Settings.SttDownloadSource.Length > 0
        ? Settings.SttDownloadSource
        : SpeechModelSource.Default(Localizer.Instance.Language);

    /// <summary>The model download in progress, kept here so it continues when Settings closes.</summary>
    public SpeechModelDownload SpeechDownload { get; } = new();

    /// <summary>Load the speech model in the background so the first dictation is quick.</summary>
    public void PreloadSpeech()
    {
        if (UsesLocalRecording) Dictation.Preload(Settings.SttModel, Settings.SttLanguage);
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
        DesktopChatBackend.Id => DesktopChatBackend.Create(Platform.CreateDesktopChat()),
        _ => new ChatBrowser(CreateBrowserOptions() with { DefaultProviderId = providerId })
            { UsesLocalVoice = _ => UsesLocalVoice }
    };

    public void RefreshChatSettings()
    {
        if (Chat is ChatBrowser browser) browser.Reconfigure(CreateBrowserOptions());
        if (Chat is DesktopChatBackend desktop) desktop.OpeningPrompt = Settings.Prompts[Localizer.Instance.Language].Selected;
    }

    public AudioCppSpeechServer SpeechServer { get; }
    public LocalVoice Voice { get; }

    /// <summary>Whether replies are read by audio.cpp rather than the site's Read aloud.</summary>
    public bool UsesLocalVoice => Settings.PlayingBackend == "audiocpp" && LocalVoiceReady;

    public bool LocalVoiceReady =>
        AudioCppInstallation.FindServer(Settings.AudiocppInstallation) is not null && File.Exists(Settings.AudiocppModelPath);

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

    public async Task OpenChatAsync(string providerId, bool attach = false)
    {
        await _switch.WaitAsync();
        try
        {
            if (_closing) return;
            if ((providerId == DesktopChatBackend.Id) != (Chat is DesktopChatBackend))
            {
                var previous = Chat;
                Chat = CreateBackend(providerId);
                ChatChanged?.Invoke(Chat);
                await previous.DisposeAsync();
                if (_closing) return;
                Chat.Start();
                PreloadSpeech();
                return;
            }
            RefreshChatSettings();
            if (attach && Chat is DesktopChatBackend) Chat.RequestReconnect();
            else Chat.OpenChat(providerId);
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
        SpeechServer.Configure(CreateAudioSettings());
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
        _speechRecognizer.Dispose();
        SpeechServer.Dispose();
        Store.SaveNow();
        try { await Chat.DisposeAsync(); }
        finally { _switch.Release(); }
    }
}
