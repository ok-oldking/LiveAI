using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LiveAI.App.ViewModels;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(SettingsViewModel vm, bool firstRun) : this()
    {
        DataContext = vm;
        DesktopModelPicker.DropDownOpened += (_, _) => vm.RefreshDesktopModels();
        foreach (var box in new[] { HoldBox, PlainBox, AddBox }) box.RecordingChanged += vm.SetRecordingShortcut;
        BrowseAudioCpp.Click += async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Choose the audio.cpp folder") });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) vm.AudioCppFolder = path;
        };
        BrowseReference.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("Choose a voice sample"),
                FileTypeFilter = [new FilePickerFileType(T("Audio")) { Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) vm.ReferenceAudio = path;
        };
        Welcome.IsVisible = firstRun;
    }

    public void ShowPage(string page) => NavList.SelectedIndex = page switch
    {
        "shortcuts" => 1, "chat" => 2, "prompts" => 3, "screenshots" => 4, "recording" => 5, "reading" => 6, "pet" => 7, "about" => 8, _ => 0,
    };
}
