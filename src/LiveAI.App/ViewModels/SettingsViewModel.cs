using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.App.Services;
using LiveAI.Core;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Pets;
using LiveAI.Core.Voice;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed record Choice(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class PetChoice(PetInfo pet)
{
    public PetInfo Pet { get; } = pet;
    public string Name => Pet.DisplayName;
    public Bitmap? Preview { get; } = LoadPreview(pet);

    private static Bitmap? LoadPreview(PetInfo pet)
    {
        try
        {
            using var sheet = new Bitmap(pet.SpritesheetPath);
            // The first idle frame, scaled to the preview size.
            var cropped = new CroppedBitmap(sheet, new Avalonia.PixelRect(0, 0, PetInfo.FrameWidth, PetInfo.FrameHeight));
            var target = new RenderTargetBitmap(new Avalonia.PixelSize(PetInfo.FrameWidth, PetInfo.FrameHeight));
            using (var context = target.CreateDrawingContext())
                context.DrawImage(cropped, new Avalonia.Rect(0, 0, PetInfo.FrameWidth, PetInfo.FrameHeight));
            return target;
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"No preview for pet {pet.Directory}: {error.Message}");
            return null;
        }
    }
}

/// <summary>Every setting is saved as soon as it changes; services pick changes up shortly after.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _applyTimer;
    private bool _loading;

    public SettingsViewModel(AppHost host)
    {
        _host = host;
        _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _applyTimer.Tick += (_, _) => { _applyTimer.Stop(); _host.ApplySettings(); RefreshVoiceStatus(); };
        Load();
    }

    private AppSettings S => _host.Settings;

    public IReadOnlyList<Choice> Languages { get; } =
        [new("", T("Follow Windows")), new("en", "English"), new("zh", "简体中文")];
    public IReadOnlyList<Choice> Sites { get; } = [new("chatgpt", "ChatGPT"), new("gemini", "Gemini")];
    public IReadOnlyList<Choice> CloseActions { get; } =
        [new("ask", T("Ask every time")), new("hide", T("Hide to tray")), new("quit", T("Quit LiveAI"))];
    public IReadOnlyList<Choice> PetIdleModes { get; } =
        [new("always", T("Always animate")), new("timed", T("Animate for a while, then rest")), new("never", T("Stay still"))];

    public ObservableCollection<PetChoice> Pets { get; } = [];
    public ObservableCollection<AudioCppModel> VoiceModels { get; } = [];
    public ObservableCollection<Choice> Gpus { get; } = [];

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
    public string VersionLabel => T("Version {0}", Version);
    public bool IsPetIdleTimed => PetIdleMode?.Value == "timed";
    public string ConfigFolder => AppPaths.ConfigDirectory;
    public string LogFolder => AppPaths.LogDirectory;

    [ObservableProperty] private Choice? _language;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _autoHide;
    [ObservableProperty] private int _subtitleRows;

    [ObservableProperty] private string _hotkeyHold = "";
    [ObservableProperty] private string _hotkeyHoldWithoutScreenshot = "";
    [ObservableProperty] private string _hotkeyAddScreenshot = "";
    [ObservableProperty] private bool _isElevated;

    [ObservableProperty] private Choice? _defaultSite;
    [ObservableProperty] private bool _browserHeadless;
    [ObservableProperty] private string _browsersFound = "";

    [ObservableProperty] private bool _captureCursor;

    [ObservableProperty] private bool _useWebVoice;
    [ObservableProperty] private bool _useLocalVoice;
    [ObservableProperty] private string _audioCppFolder = "";
    [ObservableProperty] private AudioCppModel? _voiceModel;
    [ObservableProperty] private Choice? _gpu;
    [ObservableProperty] private string _referenceAudio = "";
    [ObservableProperty] private string _referenceText = "";
    [ObservableProperty] private decimal _seed;
    [ObservableProperty] private string _voiceStatus = "";
    [ObservableProperty] private bool _voiceStatusOk;

    [ObservableProperty] private Choice? _closeAction;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ExportLogsCommand))] private bool _isExportingLogs;
    [ObservableProperty] private string _logExportStatus = "";
    [ObservableProperty] private bool _logExportFailed;
    [ObservableProperty] private PetChoice? _selectedPet;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsPetIdleTimed))] private Choice? _petIdleMode;
    [ObservableProperty] private int _petIdleSeconds;

    private void Load()
    {
        _loading = true;
        Language = Languages.FirstOrDefault(l => l.Value == S.Language) ?? Languages[0];
        StartWithWindows = _host.Platform.Desktop.StartWithSystem;
        AutoHide = S.AutoHide;
        CloseAction = CloseActions.FirstOrDefault(c => c.Value == S.CloseAction) ?? CloseActions[0];
        SubtitleRows = S.SubtitleRows;
        HotkeyHold = S.HotkeyHold;
        HotkeyHoldWithoutScreenshot = S.HotkeyHoldWithoutScreenshot;
        HotkeyAddScreenshot = S.HotkeyAddScreenshot;
        IsElevated = _host.Platform.Desktop.IsElevated;
        DefaultSite = Sites.FirstOrDefault(s => s.Value == S.DefaultProvider) ?? Sites[0];
        BrowserHeadless = S.BrowserHeadless;
        LoadBrowsers();
        CaptureCursor = S.CaptureCursor;
        UseLocalVoice = S.PlayingBackend == "audiocpp";
        UseWebVoice = !UseLocalVoice;
        AudioCppFolder = S.AudiocppInstallation;
        LoadVoiceModels();
        Gpus.Clear();
        foreach (var (index, name) in AudioCppInstallation.NvidiaGpus()) Gpus.Add(new Choice(index.ToString(), $"{index}: {name}"));
        if (Gpus.Count == 0) Gpus.Add(new Choice("0", T("Default device")));
        Gpu = Gpus.FirstOrDefault(g => g.Value == S.AudiocppGpuIndex.ToString()) ?? Gpus[0];
        ReferenceAudio = S.AudiocppRefAudioPath;
        ReferenceText = S.AudiocppPromptText;
        Seed = S.AudiocppSeed;
        Pets.Clear();
        foreach (var pet in PetCatalog.Available()) Pets.Add(new PetChoice(pet));
        var petPath = S.PetPath.Length > 0 ? Path.GetFullPath(S.PetPath) : PetCatalog.DefaultPetDirectory;
        SelectedPet = Pets.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.Pet.Directory), petPath, StringComparison.OrdinalIgnoreCase))
            ?? Pets.FirstOrDefault();
        PetIdleMode = PetIdleModes.FirstOrDefault(m => m.Value == S.PetIdleMode) ?? PetIdleModes[0];
        PetIdleSeconds = S.PetIdleSeconds;
        _loading = false;
        RefreshVoiceStatus();
    }

    private void LoadBrowsers()
    {
        var browsers = _host.Platform.Desktop.FindBrowsers();
        BrowsersFound = browsers.Count == 0 ? T("No Chrome or Edge found. Install one to use LiveAI.")
            : T("Found: {0}", string.Join(", ", browsers.Select(b => b.Name)));
    }

    private void LoadVoiceModels()
    {
        VoiceModels.Clear();
        try { foreach (var model in AudioCppInstallation.ListModels(AudioCppFolder)) VoiceModels.Add(model); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not list voice models: {error.Message}"); }
        VoiceModel = VoiceModels.FirstOrDefault(m => string.Equals(m.Path, S.AudiocppModelPath, StringComparison.OrdinalIgnoreCase))
            ?? VoiceModels.FirstOrDefault();
    }

    private void RefreshVoiceStatus()
    {
        var server = AudioCppInstallation.FindServer(AudioCppFolder);
        if (server is null)
        {
            VoiceStatusOk = false;
            VoiceStatus = AudioCppFolder.Length == 0 ? T("Choose the folder where audio.cpp is installed.")
                : T("audiocpp_server was not found in this folder.");
            return;
        }
        var missing = AudioCppInstallation.MissingCudaRuntime(Path.GetDirectoryName(server)!);
        if (missing is not null) { VoiceStatusOk = false; VoiceStatus = T("The CUDA runtime {0} is missing.", missing); return; }
        if (VoiceModels.Count == 0) { VoiceStatusOk = false; VoiceStatus = T("No voice models (.gguf) were found in this folder."); return; }
        VoiceStatusOk = true;
        VoiceStatus = T("Ready · {0} backend", AudioCppInstallation.Backend(Path.GetDirectoryName(server)!));
    }

    private void Save(Action<AppSettings> change)
    {
        if (_loading) return;
        _host.Store.Update(change);
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    partial void OnLanguageChanged(Choice? value) { if (value is not null) Save(s => s.Language = value.Value); if (!_loading && value is not null) Instance.SetLanguage(value.Value); }
    partial void OnStartWithWindowsChanged(bool value) { if (!_loading) _host.Platform.Desktop.StartWithSystem = value; }
    partial void OnAutoHideChanged(bool value) => Save(s => s.AutoHide = value);
    partial void OnCloseActionChanged(Choice? value) { if (value is not null) Save(s => s.CloseAction = value.Value); }
    partial void OnSubtitleRowsChanged(int value) => Save(s => s.SubtitleRows = value);
    partial void OnHotkeyHoldChanged(string value) => Save(s => s.HotkeyHold = value);
    partial void OnHotkeyHoldWithoutScreenshotChanged(string value) => Save(s => s.HotkeyHoldWithoutScreenshot = value);
    partial void OnHotkeyAddScreenshotChanged(string value) => Save(s => s.HotkeyAddScreenshot = value);
    partial void OnDefaultSiteChanged(Choice? value) { if (value is not null) Save(s => s.DefaultProvider = value.Value); }
    partial void OnBrowserHeadlessChanged(bool value) => Save(s => s.BrowserHeadless = value);
    partial void OnCaptureCursorChanged(bool value) => Save(s => s.CaptureCursor = value);
    partial void OnUseLocalVoiceChanged(bool value) => Save(s => s.PlayingBackend = value ? "audiocpp" : "web");
    partial void OnAudioCppFolderChanged(string value)
    {
        Save(s => s.AudiocppInstallation = value);
        if (_loading) return;
        LoadVoiceModels();
        RefreshVoiceStatus();
    }
    partial void OnVoiceModelChanged(AudioCppModel? value) { if (value is not null) Save(s => s.AudiocppModelPath = value.Path); }
    partial void OnGpuChanged(Choice? value) { if (value is not null && int.TryParse(value.Value, out var index)) Save(s => s.AudiocppGpuIndex = index); }
    partial void OnReferenceAudioChanged(string value) => Save(s => s.AudiocppRefAudioPath = value);
    partial void OnReferenceTextChanged(string value) => Save(s => s.AudiocppPromptText = value);
    partial void OnSeedChanged(decimal value) => Save(s => s.AudiocppSeed = (long)value);
    partial void OnSelectedPetChanged(PetChoice? value) { if (value is not null) Save(s => s.PetPath = value.Pet.Directory); }
    partial void OnPetIdleModeChanged(Choice? value) { if (value is not null) Save(s => s.PetIdleMode = value.Value); }
    partial void OnPetIdleSecondsChanged(int value) => Save(s => s.PetIdleSeconds = value);

    /// <summary>Global shortcuts pause while a new one is being recorded.</summary>
    public void SetRecordingShortcut(bool recording)
    {
        if (recording) _host.Platform.Hotkeys.Stop();
        else
        {
            _host.Platform.Hotkeys.SetBindings(_host.HotkeyBindings());
            _host.Platform.Hotkeys.Start();
        }
    }

    [RelayCommand] private void ShowBrowser() => _host.Browser.ShowBrowser();
    [RelayCommand] private void Reconnect() { _host.ApplySettings(); _host.Browser.RequestReconnect(); }
    [RelayCommand] private void OpenSite(string providerId) => _host.Browser.OpenSite(providerId);
    [RelayCommand] private void OpenConfigFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.ConfigDirectory);
    [RelayCommand] private void OpenLogFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.LogDirectory);

    /// <summary>Pack the latest day's logs into Downloads and show the archive in Explorer.</summary>
    [RelayCommand(CanExecute = nameof(CanExportLogs))]
    private async Task ExportLogsAsync()
    {
        IsExportingLogs = true;
        LogExportFailed = false;
        LogExportStatus = T("Packing the latest day's logs…");
        try
        {
            var result = await Task.Run(() => LogExport.Export(AppPaths.LogDirectory, Version));
            LogExportStatus = T("Exported {0} ({1:F2} MB)", Path.GetFileName(result.ArchivePath), result.SizeBytes / (1024.0 * 1024.0));
            Log.Info($"Exported the logs to {result.ArchivePath}");
            _host.Platform.Desktop.RevealFile(result.ArchivePath);
        }
        catch (Exception error)
        {
            LogExportFailed = true;
            LogExportStatus = T("Could not export the logs: {0}", error.Message);
            Log.Error("Exporting the logs failed", error);
        }
        finally
        {
            IsExportingLogs = false;
        }
    }

    private bool CanExportLogs() => !IsExportingLogs;
    [RelayCommand] private void OpenPetsFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.DownloadedPetsDirectory);

    [RelayCommand]
    private void ReloadPets()
    {
        var current = SelectedPet?.Pet.Directory;
        Pets.Clear();
        foreach (var pet in PetCatalog.Available()) Pets.Add(new PetChoice(pet));
        _loading = true;
        SelectedPet = Pets.FirstOrDefault(p => p.Pet.Directory == current) ?? Pets.FirstOrDefault();
        _loading = false;
    }

    [RelayCommand]
    private void TestVoice()
    {
        _host.ApplySettings();
        if (!_host.LocalVoiceReady) { VoiceStatusOk = false; VoiceStatus = T("Set up audio.cpp and a voice model first."); return; }
        VoiceStatus = T("Loading the voice model… the first time can take a minute.");
        _host.Voice.Reset();
        _host.Voice.Announce(T("Hello! This is how LiveAI will read replies to you."));
    }
}
