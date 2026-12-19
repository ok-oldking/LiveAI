using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using LiveAI.App.Services;
using LiveAI.App.ViewModels;
using LiveAI.App.Views;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App;

public partial class App : Application
{
    private AppHost? _host;
    private OverlayViewModel? _overlayViewModel;
    private OverlayWindow? _overlay;
    private SettingsWindow? _settings;
    private TrayIcon? _tray;
    private bool _exiting;

    /// <summary>Set by Program before start; chosen per operating system.</summary>
    public static Func<PlatformServices> PlatformFactory { get; set; } = () => throw new PlatformNotSupportedException();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var store = new SettingsStore();
            _host = new AppHost(PlatformFactory(), store);
            _overlayViewModel = new OverlayViewModel(_host);
            _overlay = new OverlayWindow(_host, _overlayViewModel);
            _overlayViewModel.SettingsRequested += () => OpenSettings();
            _overlayViewModel.CloseRequested += OnCloseRequested;
            CreateTray();
            Instance.LanguageChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateTrayMenu);

            var args = desktop.Args ?? [];
            var snapshotIndex = Array.IndexOf(args, "--snapshot");
            if (snapshotIndex >= 0 && snapshotIndex + 1 < args.Length)
            {
                // Render off-screen, so nothing covers the user's apps.
                _overlay.KeepPosition = true;
                _overlay.Position = new PixelPoint(-30000, -30000);
                _overlay.Show();
                _overlayViewModel.LoadDemo();
                var folder = Path.GetFullPath(args[snapshotIndex + 1]);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Snapshots.RenderAsync(folder, _overlay,
                    () => { OpenSettings(offscreen: true); return _settings!; }, exitAfter: !args.Contains("--keep"), Exit));
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var minimized = args.Contains("--minimized");
            if (!minimized || !store.Settings.AutoHide) _overlay.Show();
            if (args.Contains("--demo")) _overlayViewModel.LoadDemo();
            else _overlayViewModel.Start();
            if (!store.Settings.SetupCompleted)
            {
                OpenSettings(firstRun: true);
                store.Update(s => s.SetupCompleted = true);
            }
            desktop.ShutdownRequested += (_, e) =>
            {
                if (!_exiting) { e.Cancel = true; Exit(); }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTray()
    {
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LiveAI/Assets/liveai.ico"))),
            ToolTipText = "LiveAI",
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowOverlay();
        UpdateTrayMenu();
        TrayIcon.SetIcons(this, [_tray]);
    }

    private void UpdateTrayMenu()
    {
        if (_tray is null) return;
        var menu = new NativeMenu();
        void Add(string header, Action action)
        {
            var item = new NativeMenuItem(T(header));
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Show LiveAI", ShowOverlay);
        Add("Settings", () => OpenSettings());
        Add("Show chat window", () => _host?.Chat.Show());
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Exit", Exit);
        _tray.Menu = menu;
    }

    /// <summary>The overlay's close button hides to the tray or quits, as chosen once or in Settings.</summary>
    private async void OnCloseRequested()
    {
        if (_host is null || _overlay is null) return;
        var action = _host.Settings.CloseAction;
        if (action == "ask")
        {
            var choice = await new Views.CloseChoiceWindow().ShowDialog<Views.CloseChoice?>(_overlay);
            if (choice is null) return;
            action = choice.Action;
            if (choice.Remember) _host.Store.Update(s => s.CloseAction = action);
        }
        if (action == "quit") Exit();
        else _overlay.Hide();
    }

    private void ShowOverlay()
    {
        if (_overlay is null) return;
        _overlay.Reveal();
        _overlay.Activate();
    }

    private void OpenSettings(bool firstRun = false, bool offscreen = false)
    {
        if (_host is null) return;
        if (_settings is { IsVisible: true })
        {
            if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(new SettingsViewModel(_host), firstRun);
        _settings.Closed += (_, _) =>
        {
            (_settings?.DataContext as SettingsViewModel)?.Detach();
            _host.ApplySettings();
            _settings = null;
        };
        if (offscreen)
        {
            _settings.WindowStartupLocation = WindowStartupLocation.Manual;
            _settings.Position = new PixelPoint(-30000, -30000);
            _settings.ShowActivated = false;
        }
        _settings.Show();
        if (firstRun) _settings.ShowPage("chat");
    }

    private async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Info("Exiting");
        if (_tray is not null) _tray.IsVisible = false;
        _settings?.Close();
        _overlay?.Close();
        try
        {
            if (_host is not null)
                // Never hang on exit because the browser does not answer.
                await Task.WhenAny(_host.DisposeAsync().AsTask(), Task.Delay(5_000));
        }
        catch (Exception error) { Log.Error("Shutdown failed", error); }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }
}
