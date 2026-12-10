using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.App.Services;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Updates;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

/// <summary>
/// The Update card on the About page. The work is <see cref="AppUpdateService"/>'s; this keeps the
/// user told: which version, what changed, how big the download is, and what went wrong when it does.
/// </summary>
public sealed partial class SettingsViewModel
{
    private AppUpdateService? _updates;
    private AppUpdate? _update;
    private string? _downloadedPayload;

    [ObservableProperty] private bool _checkUpdates;
    [ObservableProperty] private string _mirrorCdk = "";

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand), nameof(InstallUpdateCommand))]
    private bool _isUpdateBusy;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand), nameof(OpenReleasePageCommand))]
    private bool _updateAvailable;

    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _updateFailed;
    [ObservableProperty] private string _updateNotes = "";
    [ObservableProperty] private double _updatePercent;
    [ObservableProperty] private bool _updateInProgress;
    /// <summary>True once the files are in place and only a restart is left.</summary>
    [ObservableProperty] private bool _updateReady;

    private AppUpdateService Updates => _updates ??= new AppUpdateService(() => S.MirrorCdk);

    private void LoadUpdates()
    {
        CheckUpdates = S.CheckUpdates;
        MirrorCdk = S.MirrorCdk;
        UpdateStatus = T("LiveAI {0} is installed.", Version);
        // A check costs one request; do it unasked only when the user left that on.
        if (S.CheckUpdates) _ = CheckUpdateAsync();
    }

    partial void OnCheckUpdatesChanged(bool value) => Save(s => s.CheckUpdates = value);

    partial void OnMirrorCdkChanged(string value)
    {
        Save(s => s.MirrorCdk = value.Trim());
        if (_loading) return;
        // The next check uses the new CDK; the old answer is about the old source.
        _update = null;
        UpdateAvailable = false;
        UpdateNotes = "";
        UpdateStatus = value.Trim().Length == 0
            ? T("Updates come from GitHub.")
            : T("Updates come from Mirror酱, and from GitHub when it cannot be reached.");
        UpdateFailed = false;
    }

    private bool CanCheckUpdate() => !IsUpdateBusy;

    [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
    private async Task CheckUpdateAsync()
    {
        IsUpdateBusy = true;
        UpdateFailed = false;
        UpdateReady = false;
        UpdateStatus = T("Looking for a newer LiveAI…");
        try
        {
            _update = await Updates.CheckAsync();
            if (_update is null)
            {
                UpdateAvailable = false;
                UpdateNotes = "";
                UpdateStatus = T("LiveAI {0} is the latest version.", Version);
                return;
            }

            UpdateAvailable = true;
            UpdateNotes = _update.Notes;
            UpdateStatus = !_update.CanApply
                ? T("LiveAI {0} is available, but only as an installer. Open the release page to download it.", _update.Version)
                : _update.SizeIsUpperBound
                    // The update reads only the changed files out of the package, and how much that is
                    // is known only once its index and the installed files have been compared.
                    ? T("LiveAI {0} is available from {1}. Only the files that changed are downloaded.", _update.Version, _update.Source)
                    : T("LiveAI {0} is available from {1} ({2:F1} MB).", _update.Version, _update.Source, _update.DownloadSize / 1048576d);
            Log.Info($"Update {_update.Version} found on {_update.Source}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            UpdateFailed = true;
            UpdateStatus = T("Could not check for updates: {0}", error.Message);
            Log.Warning($"The update check failed: {error.Message}");
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private bool CanInstallUpdate() => !IsUpdateBusy && UpdateAvailable && _update is { CanApply: true };

    /// <summary>Downloads what changed, puts it in place, and offers the restart that starts the new version.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (_update is not { CanApply: true } update) return;

        IsUpdateBusy = true;
        UpdateInProgress = true;
        UpdateFailed = false;
        UpdatePercent = 0;
        var target = AppContext.BaseDirectory;
        try
        {
            var progress = new Progress<UpdateProgress>(report =>
            {
                UpdatePercent = report.Percent;
                UpdateStatus = report.Detail is { Length: > 0 } detail ? $"{report.Stage} · {detail}" : report.Stage;
            });

            _downloadedPayload = await Updates.DownloadAsync(update, target, progress);
            UpdateStatus = T("Replacing the program files…");
            UpdatePercent = 97;
            var payload = _downloadedPayload;
            await Task.Run(() => AppUpdateService.Apply(payload, target));

            UpdatePercent = 100;
            UpdateReady = true;
            UpdateStatus = T("LiveAI {0} is installed. Restart to use it.", update.Version);
            Log.Info($"Updated to {update.Version} from {update.Source}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            UpdateFailed = true;
            UpdateStatus = T("The update failed: {0}", error.Message);
            Log.Error("The update failed", error);
        }
        finally
        {
            IsUpdateBusy = false;
            UpdateInProgress = false;
        }
    }

    private bool CanRestart() => UpdateReady;

    [RelayCommand(CanExecute = nameof(CanRestart))]
    private void RestartForUpdate()
    {
        _host.Store.SaveNow();
        AppRestart.Restart();
    }

    private bool CanOpenReleasePage() => _update?.ReleaseUrl is { Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanOpenReleasePage))]
    private void OpenReleasePage()
    {
        if (_update?.ReleaseUrl is { Length: > 0 } url) _host.Platform.Desktop.OpenUrl(url);
    }
}
