using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Threading;
using LiveAI.App.Services;
using LiveAI.App.ViewModels;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppHost _host = null!;
    private readonly OverlayViewModel _vm = null!;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _geometryTimer;
    private bool _placed;
    private readonly MenuFlyout ModelMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly MenuFlyout ChatsMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };

    public OverlayWindow()
    {
        InitializeComponent();
        _autoHideTimer = new DispatcherTimer();
        _autoHideTimer.Tick += (_, _) => { _autoHideTimer.Stop(); TryAutoHide(); };
        // Remember the app the user was in, so focus can go back to it after typing here.
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _focusTimer.Tick += (_, _) => _host?.Platform.Desktop.RememberForegroundWindow(OwnHandles());
        _geometryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _geometryTimer.Tick += (_, _) => { _geometryTimer.Stop(); SaveGeometry(); };
    }

    public OverlayWindow(AppHost host, OverlayViewModel vm) : this()
    {
        _host = host;
        _vm = vm;
        DataContext = vm;
        vm.OwnWindows = OwnHandles;
        vm.RevealRequested += Reveal;
        vm.AutoHideRequested += ScheduleAutoHide;
        vm.HideRequested += Hide;
        vm.RestoreFocusRequested += () => _host.Platform.Desktop.RestoreForegroundWindow();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OverlayViewModel.ModelState)) BuildModelMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.Destinations)) BuildChatsMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.ComposerHint)) UpdateKeycaps();
            else if (e.PropertyName == nameof(OverlayViewModel.ReplyText)) ScrollReplyToEnd();
            else if (e.PropertyName is nameof(OverlayViewModel.IsConnected) or nameof(OverlayViewModel.SelectedTab))
                SetHeaderVisible(IsPointerOver);
        };
        Pet.CursorPosition = () => _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;
        Header.PointerPressed += BeginDrag;
        Pet.PointerPressed += BeginDrag;
        Pet.PointerReleased += (_, _) => Pet.DragAnimation = null;
        Input.KeyDown += OnInputKeyDown;
        ResizeGrip.PointerPressed += (_, e) =>
        {
            if (!_vm.IsLocked && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginResizeDrag(WindowEdge.East, e);
                _geometryTimer.Start();
            }
        };
        SourcePicker.DropDownOpened += (_, _) => _vm.RefreshCaptureSources();
        ModelButton.Flyout = ModelMenu;
        ChatsButton.Flyout = ChatsMenu;
        ModelMenu.Opening += (_, _) => { if (_vm.ModelState.Models.Count == 0) _vm.RefreshModelOptions(); };
        ChatsMenu.Opening += (_, _) => _vm.RefreshDestinations();
        PositionChanged += (_, _) => _geometryTimer.Start();
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            BuildModelMenu();
            BuildChatsMenu();
            UpdateKeycaps();
            Infrastructure.AccessibleNames.FromToolTips(this);
        }, DispatcherPriority.Background);
        BuildModelMenu();
        BuildChatsMenu();
        UpdateKeycaps();
        SetHeaderVisible(false);
    }

    /// <summary>Skip restoring the saved position (used when rendering snapshots off-screen).</summary>
    public bool KeepPosition { get; set; }

    public IReadOnlySet<nint> OwnHandles()
    {
        var handles = new HashSet<nint>();
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows)
                if (window.TryGetPlatformHandle()?.Handle is { } handle) handles.Add(handle);
        return handles;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (TryGetPlatformHandle()?.Handle is { } handle)
            // Keep the overlay out of the screenshots it sends.
            _host.Platform.Desktop.ExcludeFromCapture(handle, true);
        if (!_placed) { _placed = true; if (!KeepPosition) RestoreGeometry(); }
        if (KeepPosition)
        {
            // Windows places a no-activate window itself on first show; move it after that.
            Position = new PixelPoint(-30000, -30000);
            Dispatcher.UIThread.Post(() => Position = new PixelPoint(-30000, -30000), DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => Infrastructure.AccessibleNames.FromToolTips(this), DispatcherPriority.Background);
        _focusTimer.Start();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveGeometry();
        base.OnClosing(e);
    }

    public new void Hide()
    {
        _focusTimer.Stop();
        base.Hide();
    }

    public void Reveal()
    {
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            Show();
            _focusTimer.Start();
        }
    }

    private void ScheduleAutoHide(int delayMs)
    {
        if (!_vm.AutoHide) return;
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(delayMs, 1));
        _autoHideTimer.Start();
    }

    private void TryAutoHide()
    {
        if (!_vm.AutoHide || !IsVisible) return;
        if (!_vm.CanAutoHide || IsPointerOver || IsActive) { ScheduleAutoHide(3_000); return; }
        Hide();
    }

    // ------------------------------------------------------------------
    // Chrome: the header shows while the mouse is over the overlay.

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        SetHeaderVisible(true);
        _autoHideTimer.Stop();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHeaderVisible(false);
        if (_vm.AutoHide) ScheduleAutoHide(4_000);
    }

    private void SetHeaderVisible(bool visible)
    {
        // Keep it visible while something in it needs attention.
        var show = visible || !_vm.IsConnected || _vm.SelectedTab is null || TabPicker.IsDropDownOpen;
        Header.Opacity = show ? 1 : 0.0;
        Header.IsHitTestVisible = true;
    }

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _vm.IsLocked) return;
        // Only empty header space and the pet start a move; buttons handle their own clicks.
        if (sender == Header && e.Source is Visual source && source != Header) return;
        if (sender == Pet) Pet.DragAnimation = "running-right";
        BeginMoveDrag(e);
        Pet.DragAnimation = null;
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _host.Platform.Desktop.RestoreForegroundWindow();
        }
    }

    private void ScrollReplyToEnd()
    {
        if (!_vm.IsReplyPending) return;
        Dispatcher.UIThread.Post(() => ReplyScroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void UpdateKeycaps()
    {
        HoldKey.Text = _host.Settings.HotkeyHold;
        PlainKey.Text = _host.Settings.HotkeyHoldWithoutScreenshot;
        AddKey.Text = _host.Settings.HotkeyAddScreenshot;
    }

    // ------------------------------------------------------------------
    // Menus

    private void BuildModelMenu()
    {
        if (ModelMenu is null) return;
        ModelMenu.Items.Clear();
        var state = _vm.ModelState;
        if (state.Models.Count == 0)
        {
            ModelMenu.Items.Add(new MenuItem { Header = T("Loading models…"), IsEnabled = false });
            return;
        }
        foreach (var model in state.Models)
        {
            var item = new MenuItem
            {
                Header = model.Badge.Length > 0 ? $"{model.Label}  ·  {model.Badge}" : model.Label,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = model.Id == state.SelectedModelId,
            };
            if (model.Description.Length > 0) ToolTip.SetTip(item, model.Description);
            if (model.Levels.Count > 0)
            {
                item.Items.Add(new MenuItem { Header = T(state.ThinkingHeader), IsEnabled = false });
                foreach (var level in model.Levels)
                {
                    var levelItem = new MenuItem
                    {
                        Header = level.Label,
                        ToggleType = MenuItemToggleType.Radio,
                        IsChecked = model.Id == state.SelectedModelId && level.Id == state.SelectedThinkingId,
                    };
                    if (level.Description.Length > 0) ToolTip.SetTip(levelItem, level.Description);
                    levelItem.Click += (_, _) => _vm.SelectModel(model.Id, level.Id);
                    item.Items.Add(levelItem);
                }
            }
            else item.Click += (_, _) => _vm.SelectModel(model.Id, "");
            ModelMenu.Items.Add(item);
        }
    }

    private void BuildChatsMenu()
    {
        if (ChatsMenu is null) return;
        ChatsMenu.Items.Clear();
        var newChat = new MenuItem { Header = T("New chat"), Icon = MenuIcon("IconPlus") };
        newChat.Click += (_, _) => _vm.NewChatCommand.Execute(null);
        ChatsMenu.Items.Add(newChat);
        AddDestinations(T("Projects"), _vm.Destinations.Projects);
        AddDestinations(T("Recent chats"), _vm.Destinations.Chats);
        ChatsMenu.Items.Add(new Separator());
        var open = new MenuItem { Header = T("Open a chat site") };
        foreach (var site in _host.Browser.Providers.Values)
        {
            var siteItem = new MenuItem { Header = site.DisplayName };
            siteItem.Click += (_, _) => _vm.OpenSite(site.Id);
            open.Items.Add(siteItem);
        }
        ChatsMenu.Items.Add(open);
        var show = new MenuItem { Header = T("Show the browser"), Icon = MenuIcon("IconBrowser") };
        show.Click += (_, _) => _vm.ShowBrowserCommand.Execute(null);
        ChatsMenu.Items.Add(show);
    }

    private void AddDestinations(string header, IReadOnlyList<Destination> destinations)
    {
        if (destinations.Count == 0) return;
        ChatsMenu.Items.Add(new Separator());
        ChatsMenu.Items.Add(new MenuItem { Header = header, IsEnabled = false });
        foreach (var destination in destinations.Take(12))
        {
            var item = new MenuItem { Header = destination.Title };
            item.Click += (_, _) => _vm.OpenDestination(destination);
            ChatsMenu.Items.Add(item);
        }
    }

    private static PathIcon MenuIcon(string key) =>
        new() { Data = (Avalonia.Media.Geometry)Application.Current!.FindResource(key)!, Width = 12, Height = 12 };

    // ------------------------------------------------------------------
    // Geometry

    private void RestoreGeometry()
    {
        var saved = _host.Settings.WindowGeometry;
        var screen = Screens.Primary;
        if (saved is [var x, var y, var w, ..] && Screens.ScreenFromPoint(new PixelPoint(x + 40, y + 40)) is not null)
        {
            Width = Math.Clamp(w / DesktopScaling, MinWidth, MaxWidth);
            Position = new PixelPoint(x, y);
            return;
        }
        if (screen is null) return;
        // First run: bottom centre of the primary screen, above the taskbar.
        var area = screen.WorkingArea;
        var width = (int)(Width * screen.Scaling);
        Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y + area.Height - (int)(340 * screen.Scaling));
    }

    private void SaveGeometry()
    {
        if (_host is null || !IsVisible || KeepPosition) return;
        var geometry = new List<int> { Position.X, Position.Y, (int)(Bounds.Width * DesktopScaling), (int)(Bounds.Height * DesktopScaling) };
        if (!geometry.SequenceEqual(_host.Settings.WindowGeometry)) _host.Store.Update(s => s.WindowGeometry = geometry);
    }
}
