using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private DesktopChatBackend? _desktop;
    private bool _updatingModels;
    public bool IsDesktopProvider => DefaultSite?.Value == DesktopChatBackend.Id;
    public bool DesktopConnected => _desktop?.Connection.Connected == true;
    public bool DesktopConnecting => _desktop?.Connection.Connecting == true;
    public string DesktopStatus => DesktopConnecting ? T("Connecting to Codex Desktop…") :
        DesktopConnected ? T("Connected") : T("Not connected");
    public string DesktopDetail => _desktop?.Connection.Detail is { Length: > 0 } detail && !DesktopConnecting ? T(detail) : "";
    public string DesktopConnectLabel => DesktopConnected ? T("Reconnect") : T("Connect to Codex Desktop");
    public bool UseDesktopDictation
    {
        get => IsDesktopProvider && !UseLocalRecording;
        set { if (IsDesktopProvider) UseLocalRecording = !value; }
    }

    [ObservableProperty] private IReadOnlyList<Choice> _desktopModels = [];
    [ObservableProperty] private Choice? _desktopModel;
    [ObservableProperty] private string _desktopModelError = "";

    private void TrackBackend(IChatBackend? chat)
    {
        if (_desktop != null)
        {
            _desktop.ConnectionStateChanged -= DesktopChanged;
            _desktop.ModelStateChanged -= DesktopModelsChanged;
            _desktop.ModelSelected -= DesktopModelSelected;
        }
        _desktop = chat as DesktopChatBackend;
        if (_desktop != null)
        {
            _desktop.ConnectionStateChanged += DesktopChanged;
            _desktop.ModelStateChanged += DesktopModelsChanged;
            _desktop.ModelSelected += DesktopModelSelected;
        }
        RefreshDesktopStatus();
        UpdateDesktopModels(_desktop?.Models ?? ModelPickerState.Empty);
    }

    private void DesktopChanged() => Dispatcher.UIThread.Post(RefreshDesktopStatus);

    private void RefreshDesktopStatus()
    {
        OnPropertyChanged(nameof(DesktopConnected));
        OnPropertyChanged(nameof(DesktopConnecting));
        OnPropertyChanged(nameof(DesktopStatus));
        OnPropertyChanged(nameof(DesktopDetail));
        OnPropertyChanged(nameof(DesktopConnectLabel));
    }

    private void DesktopModelsChanged(string session, ModelPickerState models) =>
        Dispatcher.UIThread.Post(() => { if (_desktop?.CurrentSessionId == session) UpdateDesktopModels(models); });

    private void UpdateDesktopModels(ModelPickerState state)
    {
        _updatingModels = true;
        DesktopModelError = "";
        var choices = state.Models.Select(m => new Choice(m.Id, m.Label)).ToList();
        if (choices.Count == 0 && state.SelectedModelId.Length > 0)
            choices.Add(new Choice(state.SelectedModelId, state.SelectedModelId));
        DesktopModels = choices;
        DesktopModel = choices.FirstOrDefault(m => m.Value == state.SelectedModelId);
        _updatingModels = false;
    }

    private void DesktopModelSelected(bool success, string error) => Dispatcher.UIThread.Post(() =>
    {
        if (!success && _desktop != null)
        {
            UpdateDesktopModels(_desktop.Models);
            DesktopModelError = T(error);
        }
    });

    public void RefreshDesktopModels()
    {
        if (_desktop?.CurrentSessionId is { } session) _desktop.RequestModelOptions(session);
    }

    partial void OnDesktopModelChanged(Choice? value)
    {
        if (!_updatingModels && value != null && _desktop?.CurrentSessionId is { } session &&
            value.Value != _desktop.Models.SelectedModelId)
            _desktop.RequestSelectModel(session, value.Value, "");
    }
}
