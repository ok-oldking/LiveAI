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
        WindowsVoices = host.Platform.SystemVoices.Select(v => new Choice(v.Id, $"{v.Device} · {v.Language}")).ToList();
        _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _applyTimer.Tick += (_, _) => { _applyTimer.Stop(); _host.ApplySettings(); RefreshVoiceStatus(); };
        Load();
        _host.Store.Changed += SyncPromptSelection;
    }

    private AppSettings S => _host.Settings;

    public IReadOnlyList<Choice> Languages { get; } =
        [new("", T("Follow Windows")), new("en", "English"), new("zh", "简体中文")];
    public IReadOnlyList<Choice> Sites { get; } =
    [
        new("chatgpt", "ChatGPT"), new("gemini", "Gemini"),
        new(Core.Chat.CodexAppServerBackend.Id, "Codex"), new(Core.Chat.ClaudeCodeBackend.Id, "Claude Code")
    ];
    public bool IsLocalProvider => IsCodexProvider || IsClaudeProvider;
    public bool IsClaudeProvider => DefaultSite?.Value == Core.Chat.ClaudeCodeBackend.Id;
    public bool IsCodexProvider => DefaultSite?.Value == Core.Chat.CodexAppServerBackend.Id;
    public IReadOnlyList<Choice> CloseActions { get; } =
        [new("ask", T("Ask every time")), new("hide", T("Hide to tray")), new("quit", T("Quit LiveAI"))];
    public IReadOnlyList<Choice> PetIdleModes { get; } =
        [new("always", T("Always animate")), new("timed", T("Animate for a while, then rest")), new("never", T("Stay still"))];

    public ObservableCollection<PetChoice> Pets { get; } = [];
    public ObservableCollection<AudioCppModel> VoiceModels { get; } = [];
    public ObservableCollection<Choice> Gpus { get; } = [];
    public ObservableCollection<Choice> SpeechModelChoices { get; } = [];
    [ObservableProperty] private IReadOnlyList<Choice> _speechSources = [];
    public ObservableCollection<Choice> Microphones { get; } = [];

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
    public string VersionLabel => T("Version {0}", Version);
    public bool IsPetIdleTimed => PetIdleMode?.Value == "timed";
    public string ConfigFolder => AppPaths.ConfigDirectory;
    public string LogFolder => AppPaths.LogDirectory;

    [ObservableProperty] private Choice? _language;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _autoHide;

    [ObservableProperty] private string _hotkeyHold = "";
    [ObservableProperty] private string _hotkeyHoldWithoutScreenshot = "";
    [ObservableProperty] private string _hotkeyAddScreenshot = "";
    [ObservableProperty] private bool _isElevated;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCodexProvider), nameof(IsClaudeProvider), nameof(IsLocalProvider))] private Choice? _defaultSite;
    [ObservableProperty] private bool _browserHeadless;
    [ObservableProperty] private string _browsersFound = "";

    [ObservableProperty] private bool _captureCursor;

    [ObservableProperty] private bool _useLocalRecording;
    [ObservableProperty] private bool _useWebRecording;
    [ObservableProperty] private Choice? _speechModel;
    [ObservableProperty] private Choice? _microphone;
    [ObservableProperty] private Choice? _speechSource;
    [ObservableProperty] private bool _speechModelInstalled;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DownloadSpeechModelCommand), nameof(DeleteSpeechModelCommand))]
    private bool _isDownloadingSpeech;
    [ObservableProperty] private double _speechDownloadPercent;
    [ObservableProperty] private string _speechModelStatus = "";
    [ObservableProperty] private bool _speechModelStatusError;

    public bool HasWindowsVoices => _host.Platform.SystemVoices.Count > 0;
    public bool UseWindowsVoice { get => _host.PlayingBackend == "windows"; set { if (value) SelectReader("windows"); } }
    public bool UseSherpaVoice { get => _host.PlayingBackend == "sherpa"; set { if (value) SelectReader("sherpa"); } }
    public bool UseAudioCpp { get => _host.PlayingBackend == "audiocpp"; set { if (value) SelectReader("audiocpp"); } }
    public bool UseWebVoice { get => _host.PlayingBackend == "web"; set { if (value) SelectReader("web"); } }
    public IReadOnlyList<Choice> WindowsVoices { get; }
    [ObservableProperty] private Choice? _windowsVoice;
    public string KokoroDescription => T("Chinese and English on CPU · {0} download", KokoroSpeech.Model.SizeLabel);
    [ObservableProperty] private IReadOnlyList<string> _kokoroSpeakers = [];
    [ObservableProperty] private int _kokoroSpeakerIndex;
    [ObservableProperty] private bool _kokoroInstalled;
    [ObservableProperty] private bool _isDownloadingKokoro;
    [ObservableProperty] private double _kokoroDownloadPercent;
    private bool _testingVoice;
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
        HotkeyHold = S.HotkeyHold;
        HotkeyHoldWithoutScreenshot = S.HotkeyHoldWithoutScreenshot;
        HotkeyAddScreenshot = S.HotkeyAddScreenshot;
        IsElevated = _host.Platform.Desktop.IsElevated;
        DefaultSite = Sites.FirstOrDefault(s => s.Value == S.DefaultProvider) ?? Sites[0];
        BrowserHeadless = S.BrowserHeadless;
        LoadBrowsers();
        LoadPrompts();
        CaptureCursor = S.CaptureCursor;
        UseLocalRecording = IsLocalProvider || S.RecordingBackend == "sherpa";
        UseWebRecording = !UseLocalRecording;
        LoadSpeechModels();
        LoadSpeechSource();
        _host.SpeechDownload.Changed += OnSpeechDownloadChanged;
        Microphones.Clear();
        Microphones.Add(new Choice("", T("Windows default")));
        foreach (var name in _host.Dictation.InputDevices()) Microphones.Add(new Choice(name, name));
        if (S.SttInputDevice.Length > 0 && Microphones.All(m => m.Value != S.SttInputDevice))
            Microphones.Add(new Choice(S.SttInputDevice, T("{0} (not connected)", S.SttInputDevice)));
        Microphone = Microphones.FirstOrDefault(m => m.Value == S.SttInputDevice) ?? Microphones[0];
        WindowsVoice = WindowsVoices.FirstOrDefault(v => v.Value == _host.WindowsVoice?.Id);
        LoadKokoroSpeakers();
        _host.KokoroDownload.Changed += OnKokoroDownloadChanged;
        _host.Voice.Completed += OnVoiceCompleted;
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
        LoadUpdates();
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

    // ------------------------------------------------------------------
    // Speech models

    private void LoadSpeechModels()
    {
        var wasLoading = _loading;
        _loading = true;
        var selected = SpeechModel?.Value ?? S.SttModel;
        SpeechModelChoices.Clear();
        foreach (var model in SpeechModels.Choices(selected))
        {
            var installed = SpeechModels.IsInstalled(model) ? "✓ " : "";
            SpeechModelChoices.Add(new Choice(model.Key, $"{installed}{T(model.Languages)} · {model.Label} · {model.SizeLabel}"));
        }
        SpeechModel = SpeechModelChoices.FirstOrDefault(c => c.Value == selected) ?? SpeechModelChoices[0];
        _loading = wasLoading;
        RefreshSpeechModel();
    }

    private void OnSpeechDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        var download = _host.SpeechDownload;
        // A finished download changes the "downloaded" marks in the list.
        if (!download.IsRunning && IsDownloadingSpeech) LoadSpeechModels();
        else RefreshSpeechModel();
    });

    private void LoadSpeechSource()
    {
        SpeechSources = SpeechModelSource.All.Select(s => new Choice(s.Key, T(s.Label))).ToList();
        SpeechSource = SpeechSources.First(c => c.Value == _host.SpeechDownloadSource);
    }

    private static string DownloadStatus(string model, SpeechDownloadProgress progress)
    {
        var source = SpeechModelSource.All.First(s => s.Key == progress.Source);
        return T("Downloading {0} from {1}: {2:F0} of {3:F0} MiB", model, T(source.Label),
            progress.Downloaded / 1048576d, progress.Total / 1048576d);
    }

    private void RefreshSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        var model = SpeechModels.Get(choice.Value);
        var download = _host.SpeechDownload;
        IsDownloadingSpeech = download.IsRunning;
        SpeechModelInstalled = SpeechModels.IsInstalled(model);
        SpeechModelStatusError = false;
        if (download.IsRunning && download.Progress is { } progress)
        {
            SpeechDownloadPercent = progress.Fraction * 100;
            SpeechModelStatus = DownloadStatus(SpeechModels.Get(download.ModelKey!).Label, progress);
        }
        else if (download.ModelKey == model.Key && download.Error.Length > 0)
        {
            SpeechModelStatus = T(download.Error);
            SpeechModelStatusError = download.Error != "Download cancelled";
        }
        else SpeechModelStatus = SpeechModelInstalled
            ? T("Ready. Stored in {0}", SpeechModels.Directory(model))
            : T("Not downloaded yet ({0}). Hold-to-talk needs it.", model.SizeLabel);
    }

    private bool CanChangeSpeechModel() => !IsDownloadingSpeech;

    [RelayCommand(CanExecute = nameof(CanChangeSpeechModel))]
    private void DownloadSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        var model = SpeechModels.Get(choice.Value);
        _host.Dictation.Unload(model.Key);
        _host.SpeechDownload.Start(model, _host.SpeechDownloadSource, () =>
        {
            if (S.SttModel == model.Key) _host.PreloadSpeech();
        });
    }

    [RelayCommand]
    private void CancelSpeechDownload() => _host.SpeechDownload.Cancel();

    [RelayCommand(CanExecute = nameof(CanChangeSpeechModel))]
    private void DeleteSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        var model = SpeechModels.Get(choice.Value);
        try
        {
            _host.Dictation.Unload(model.Key);
            SpeechModels.Delete(model);
            Log.Info($"Deleted speech model {model.Key}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not delete the speech model", error);
        }
        LoadSpeechModels();
    }

    /// <summary>Stop listening to the download when the window closes.</summary>
    public void Detach()
    {
        _host.SpeechDownload.Changed -= OnSpeechDownloadChanged;
        _host.KokoroDownload.Changed -= OnKokoroDownloadChanged;
        _host.Voice.Completed -= OnVoiceCompleted;
        _host.Store.Changed -= SyncPromptSelection;
    }

    private void RefreshVoiceStatus()
    {
        if (UseWebVoice) return;
        if (UseWindowsVoice)
        {
            VoiceStatusOk = HasWindowsVoices;
            VoiceStatus = T("Add more voices in Windows Settings → Time & language → Speech.");
            return;
        }
        if (UseSherpaVoice)
        {
            var download = _host.KokoroDownload;
            IsDownloadingKokoro = download.IsRunning;
            KokoroInstalled = SpeechModels.IsInstalled(KokoroSpeech.Model);
            VoiceStatusOk = KokoroInstalled && !IsDownloadingKokoro;
            if (IsDownloadingKokoro && download.Progress is { } progress)
            {
                KokoroDownloadPercent = progress.Fraction * 100;
                VoiceStatus = DownloadStatus(KokoroSpeech.Model.Label, progress);
            }
            else VoiceStatus = KokoroInstalled ? T("Ready · {0} backend", "CPU")
                : download.Error.Length > 0 ? T(download.Error) : T("Download Kokoro once to read replies offline.");
            return;
        }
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
        if (!_host.UsesLocalVoice) { VoiceStatusOk = false; VoiceStatus = T("Set up audio.cpp and a voice model first."); return; }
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

    partial void OnLanguageChanged(Choice? value)
    {
        if (_loading || value is null) return;
        Save(s => s.Language = value.Value);
        Instance.SetLanguage(value.Value);
        // Replacing translated items can temporarily reselect the previous ComboBox entry.
        _loading = true;
        try
        {
            LoadSpeechSource();
            LoadKokoroSpeakers();
        }
        finally { _loading = false; }
        OnPropertyChanged(nameof(KokoroDescription));
        LoadPrompts();
    }
    partial void OnStartWithWindowsChanged(bool value) { if (!_loading) _host.Platform.Desktop.StartWithSystem = value; }
    partial void OnAutoHideChanged(bool value) => Save(s => s.AutoHide = value);
    partial void OnCloseActionChanged(Choice? value) { if (value is not null) Save(s => s.CloseAction = value.Value); }
    partial void OnHotkeyHoldChanged(string value) => Save(s => s.HotkeyHold = value);
    partial void OnHotkeyHoldWithoutScreenshotChanged(string value) => Save(s => s.HotkeyHoldWithoutScreenshot = value);
    partial void OnHotkeyAddScreenshotChanged(string value) => Save(s => s.HotkeyAddScreenshot = value);
    partial void OnDefaultSiteChanged(Choice? value)
    {
        if (value == null) return;
        Save(s => s.DefaultProvider = value.Value);
        var loading = _loading;
        _loading = true;
        UseLocalRecording = IsLocalProvider || S.RecordingBackend == "sherpa";
        UseWebRecording = !UseLocalRecording;
        _loading = loading;
        if (!loading) _ = _host.OpenChatAsync(value.Value, switchOnly: true);
    }
    partial void OnBrowserHeadlessChanged(bool value) => Save(s => s.BrowserHeadless = value);
    partial void OnCaptureCursorChanged(bool value) => Save(s => s.CaptureCursor = value);
    partial void OnUseLocalRecordingChanged(bool value)
    {
        UseWebRecording = !value;
        if (IsLocalProvider) { if (!value) UseLocalRecording = true; return; }
        Save(s => s.RecordingBackend = value ? "sherpa" : "web");
    }
    partial void OnSpeechModelChanged(Choice? value)
    {
        if (value is null) return;
        Save(s => s.SttModel = value.Value);
        RefreshSpeechModel();
    }
    // Saved only when changed here, so the default keeps following the app's language until then.
    partial void OnSpeechSourceChanged(Choice? value)
    {
        if (value is not null && value.Value != _host.SpeechDownloadSource) Save(s => s.SttDownloadSource = value.Value);
    }
    partial void OnMicrophoneChanged(Choice? value) { if (value is not null) Save(s => s.SttInputDevice = value.Value); }
    private void SelectReader(string backend)
    {
        if (_loading || backend == _host.PlayingBackend) return;
        _testingVoice = false;
        Save(s => s.PlayingBackend = backend);
        _host.ApplyVoiceSettings();
        OnPropertyChanged(nameof(UseWindowsVoice));
        OnPropertyChanged(nameof(UseSherpaVoice));
        OnPropertyChanged(nameof(UseAudioCpp));
        OnPropertyChanged(nameof(UseWebVoice));
        RefreshVoiceStatus();
    }

    partial void OnWindowsVoiceChanged(Choice? value) { if (value is not null) Save(s => s.WindowsVoiceId = value.Value); }
    private void LoadKokoroSpeakers()
    {
        KokoroSpeakers = KokoroSpeaker.All.Select(speaker =>
        {
            var name = Instance.Language == "zh" ? speaker.ChineseName ?? speaker.Name : speaker.Name;
            var sex = speaker.IsFemale ? T("Female") : T("Male");
            return $"{name} · {sex} · {T(speaker.Language)}";
        }).ToArray();
        KokoroSpeakerIndex = S.KokoroSpeaker;
    }

    partial void OnKokoroSpeakerIndexChanged(int value)
    {
        // Replacing the translated labels briefly clears the ComboBox selection.
        if (value >= 0 && value != S.KokoroSpeaker) Save(s => s.KokoroSpeaker = value);
    }

    private void OnKokoroDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (UseSherpaVoice) RefreshVoiceStatus();
    });

    [RelayCommand]
    private void DownloadKokoro() => _host.KokoroDownload.Start(KokoroSpeech.Model, _host.SpeechDownloadSource);

    [RelayCommand]
    private void CancelKokoroDownload() => _host.KokoroDownload.Cancel();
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

    [RelayCommand] private void ShowBrowser() => _host.Chat.Show();
    [RelayCommand] private void Reconnect() { _host.ApplySettings(); _host.Chat.RequestReconnect(); }
    [RelayCommand] private Task OpenSiteAsync(string providerId) => _host.OpenChatAsync(providerId);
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
        _applyTimer.Stop();
        _host.ApplySettings();
        if (!_host.UsesLocalVoice) { RefreshVoiceStatus(); return; }
        VoiceStatus = UseAudioCpp ? T("Loading the voice model… the first time can take a minute.") : "";
        _host.Voice.Reset();
        _testingVoice = true;
        const string sample = "Hello! This is how LiveAI will read replies to you.";
        var preview = UseWindowsVoice ? _host.WindowsVoice?.Language.Split('-')[0] switch
        {
            "en" => sample,
            "zh" => "你好！LiveAI 会用这个声音为你朗读回复。",
            _ => T(sample),
        } : UseSherpaVoice ? "你好！现在可以用中文和 English 朗读回复。" : T(sample);
        _host.Voice.Announce(preview);
    }

    private void OnVoiceCompleted(bool success, string message) => Dispatcher.UIThread.Post(() =>
    {
        if (!_testingVoice) return;
        _testingVoice = false;
        if (success) RefreshVoiceStatus();
        else VoiceStatus = T(message);
    });
}
