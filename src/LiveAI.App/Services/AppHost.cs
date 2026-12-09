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
        Browser = new ChatBrowser(CreateBrowserOptions()) { UsesLocalVoice = _ => UsesLocalVoice };
        SpeechServer = new AudioCppSpeechServer { ServerStarted = platform.Desktop.EndWithApp };
        SpeechServer.Configure(CreateAudioSettings());
        Voice = new LocalVoice(SpeechServer, platform.Audio);
    }

    public PlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public AppSettings Settings => Store.Settings;
    public ChatBrowser Browser { get; }
    public AudioCppSpeechServer SpeechServer { get; }
    public LocalVoice Voice { get; }

    /// <summary>Whether replies are read by audio.cpp rather than the site's Read aloud.</summary>
    public bool UsesLocalVoice => Settings.PlayingBackend == "audiocpp" && LocalVoiceReady;

    public bool LocalVoiceReady =>
        AudioCppInstallation.FindServer(Settings.AudiocppInstallation) is not null && File.Exists(Settings.AudiocppModelPath);

    public BrowserOptions CreateBrowserOptions()
    {
        var browsers = Platform.Desktop.FindBrowsers();
        var channels = browsers.Count > 0 ? browsers.Select(b => b.Channel).ToList() : ["chrome", "msedge"];
        return new BrowserOptions(Settings.BrowserMode, Settings.BrowserHeadless, Settings.BrowserProfile,
            Settings.DefaultProvider, channels, browsers.Select(b => b.UserDataDirectory).ToList(),
            // Only the real settings folder inherits Live GPT's sign-ins, not a --config-dir test folder.
            ImportLegacyProfile: AppPaths.ConfigDirectory == AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName));
    }

    public AudioCppSettings CreateAudioSettings() => new(Settings.AudiocppInstallation, Settings.AudiocppModelPath,
        Settings.AudiocppGpuIndex, Settings.AudiocppRefAudioPath, Settings.AudiocppPromptText, Settings.AudiocppSeed);

    /// <summary>Apply settings that services read once: browser, voice and shortcuts.</summary>
    public void ApplySettings()
    {
        Localizer.Instance.SetLanguage(Settings.Language);
        Browser.Reconfigure(CreateBrowserOptions());
        SpeechServer.Configure(CreateAudioSettings());
        Platform.Hotkeys.SetBindings(HotkeyBindings());
        if (UsesLocalVoice) Voice.Preload();
    }

    public IReadOnlyDictionary<HotkeyAction, string> HotkeyBindings() => new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.HoldWithScreenshot] = Settings.HotkeyHold,
        [HotkeyAction.HoldWithoutScreenshot] = Settings.HotkeyHoldWithoutScreenshot,
        [HotkeyAction.AddScreenshot] = Settings.HotkeyAddScreenshot,
    };

    public async ValueTask DisposeAsync()
    {
        Platform.Hotkeys.Stop();
        Voice.Dispose();
        SpeechServer.Dispose();
        Store.SaveNow();
        await Browser.DisposeAsync();
    }
}
