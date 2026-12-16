using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Threading;
using LiveAI.App.Services;
using LiveAI.App.ViewModels;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppHost _host = null!;
    private readonly OverlayViewModel _vm = null!;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _geometryTimer;
    private readonly DispatcherTimer _viewTimer;
    private (int X, int Y)? _lastCursor;
    private nint _lastForeground;
    private DateTime _attentionUntil;
    private double _contentWidth;
    private bool _placed;
    /// <summary>A grip drag: where it started, and the width and conversation height then.</summary>
    private sealed record ResizeDrag(PixelPoint Start, double Width, double Height, bool Horizontal, bool Vertical);
    private ResizeDrag? _resizeStart;
    private readonly MenuFlyout ModelMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly ObservableCollection<MenuItem> _modelItems = [];
    private readonly ObservableCollection<MenuItem> _recentItems = [];
    private readonly MenuFlyout RecentMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };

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
        _viewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _viewTimer.Tick += (_, _) => UpdateView();
    }

    public OverlayWindow(AppHost host, OverlayViewModel vm) : this()
    {
        _host = host;
        _vm = vm;
        DataContext = vm;
        vm.OwnWindows = OwnHandles;
        vm.RevealRequested += Reveal;
        vm.HistoryChanged += () => Dispatcher.UIThread.Post(() => ReplyScroller.ScrollToEnd(), DispatcherPriority.Background);
        vm.AutoHideRequested += ScheduleAutoHide;
        AddHandler(Controls.ReplyView.LinkClickedEvent, (_, e) => _host.Platform.Desktop.OpenUrl(e.Url));
        AddHandler(Controls.ChatPictures.ViewRequestedEvent, (_, e) => ImageViewerWindow.Open(this, e.Pictures, e.Index));
        // Give focus back to the app the user typed from, but only if the overlay still has it:
        // a send can take seconds, and the user may have switched windows meanwhile.
        vm.RestoreFocusRequested += () => { if (IsActive) _host.Platform.Desktop.RestoreForegroundWindow(); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OverlayViewModel.ModelState) or nameof(OverlayViewModel.ModelLoadError)) BuildModelMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.ComposerHint)) UpdateKeycaps();
            else if (e.PropertyName == nameof(OverlayViewModel.ReplyText)) { ScrollReplyToEnd(); FollowVoice(); }
            else if (e.PropertyName is nameof(OverlayViewModel.ReadingProgress) or nameof(OverlayViewModel.IsReading))
                FollowVoice();
        };
        Pet.CursorPosition = () => _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;
        Header.PointerPressed += BeginDrag;
        // Preserve room for the selector labels when the overlay is narrow.
        Header.SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 490;
            NewChatLabel.IsVisible = PromptIcon.IsVisible = ProjectIcon.IsVisible = ModelIcon.IsVisible = wide;
            PromptButton.Padding = ProjectButton.Padding = ModelButton.Padding = new Thickness(wide ? 10 : 5, 0);
        };
        Pet.PointerPressed += BeginDrag;
        Pet.PointerReleased += (_, _) => Pet.DragAnimation = null;
        Input.KeyDown += OnInputKeyDown;
        // The window is not resizable by the system (that would stop it sizing to its content),
        // so the grips resize it themselves: the right edge sets the width, the top edge the
        // conversation's height (growing upward), the top-right corner both.
        WireResizeGrip(ResizeGrip, horizontal: true, vertical: false);
        WireResizeGrip(TopGrip, horizontal: false, vertical: true);
        WireResizeGrip(CornerGrip, horizontal: true, vertical: true);
        SourcePicker.DropDownOpened += (_, _) => _vm.RefreshCaptureSources();
        WirePickers();
        ModelButton.Flyout = ModelMenu;
        ModelMenu.ItemsSource = _modelItems;
        RecentButton.Flyout = RecentMenu;
        RecentMenu.ItemsSource = _recentItems;
        RecentMenu.Opening += (_, _) =>
        {
            BuildRecentMenu([], _vm.Session == null ? "Wait for the chat to be ready" : "Loading recent chats…");
            _vm.RefreshRecentChats();
        };
        vm.RecentChatsLoaded += BuildRecentMenu;
        ModelMenu.Opening += (_, _) => { if (_vm.IsDesktopChat || _vm.ModelState.Models.Count == 0) _vm.RefreshModelOptions(); };
        PositionChanged += (_, _) => _geometryTimer.Start();
        Resized += (_, _) =>
        {
            // A native resize during a window drag can turn off automatic height even
            // with CanResize=false. Only the conversation has a user-chosen height.
            if (SizeToContent == SizeToContent.Height) return;
            SizeToContent = SizeToContent.Height;
            InvalidateMeasure();
        };
        SizeChanged += KeepBottomEdge;
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            BuildModelMenu();
            UpdateKeycaps();
            Infrastructure.AccessibleNames.FromToolTips(this);
        }, DispatcherPriority.Background);
        BuildModelMenu();
        UpdateKeycaps();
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
        if (!_placed) { _placed = true; if (!KeepPosition) RestoreGeometry(); }
        if (KeepPosition)
        {
            // Windows places a no-activate window itself on first show; move it after that.
            Position = new PixelPoint(-30000, -30000);
            Dispatcher.UIThread.Post(() => Position = new PixelPoint(-30000, -30000), DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => Infrastructure.AccessibleNames.FromToolTips(this), DispatcherPriority.Background);
        _focusTimer.Start();
        // Snapshots show the full view; the live overlay follows the mouse.
        if (KeepPosition) SetView(expanded: true, content: true);
        else _viewTimer.Start();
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
        if (!_vm.CanAutoHide || IsPointerOver || IsActive || ImageViewerWindow.IsOpen) { ScheduleAutoHide(3_000); return; }
        Hide();
    }

    // ------------------------------------------------------------------
    // Views, chosen by where the mouse is:
    // - only the pet, while the mouse is elsewhere and nothing is going on;
    // - the small view (subtitle rows, no controls) while the mouse is over the pet, and for
    //   a few seconds around anything going on (a reply, reading aloud, dictation, an error);
    // - the full view (header, conversation, composer; the pet steps aside) once the mouse
    //   moves over the small view. It stays while the mouse is within reach of the window.

    private static readonly TimeSpan AttentionLinger = TimeSpan.FromSeconds(5);

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _autoHideTimer.Stop();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_vm.AutoHide) ScheduleAutoHide(4_000);
    }

    private void UpdateView()
    {
        // A minimized window (Show desktop) reports no real position; changing views then
        // would move the bottom edge.
        if (!IsVisible || WindowState == WindowState.Minimized || _resizeStart is not null) return;
        var cursor = _host.Platform.Desktop.TryGetCursorPosition(out var cx, out var cy) ? (cx, cy) : ((int, int)?)null;
        var moved = cursor != _lastCursor;
        _lastCursor = cursor;
        var now = DateTime.UtcNow;
        if (_vm.NeedsAttention) _attentionUntil = now + AttentionLinger;
        var attention = now < _attentionUntil;
        // Another app became active (Alt+Tab, a taskbar click): the overlay stays on top of
        // everything, so the full view must not cover the window the user switched to.
        var foreground = _host.Platform.Desktop.ForegroundWindow();
        var switchedAway = foreground != _lastForeground && foreground != 0 && !OwnHandles().Contains(foreground);
        _lastForeground = foreground;

        if (_vm.IsExpanded)
        {
            if (switchedAway && !_projectMenu.IsOpen)
            {
                Log.Info("Another window became active; leaving the full view");
                SetView(expanded: false, content: attention);
                return;
            }
            if (KeepFullView() || (cursor is { } c && Inflated(ScreenRect(this), 0.05).Contains(new PixelPoint(c.Item1, c.Item2))))
                return;
            SetView(expanded: false, content: attention);
            if (_vm.AutoHide) ScheduleAutoHide(attention ? 5_000 : 0);
            return;
        }
        var point = cursor is { } p ? new PixelPoint(p.Item1, p.Item2) : (PixelPoint?)null;
        var overPet = point is { } at && ScreenRect(Pet).Contains(at);
        // Expand only when the mouse moves over the small view, not when the view appears under it.
        if (point is { } over && !overPet && moved && _vm.IsContentVisible && ScreenRect(Panel).Contains(over))
        {
            SetView(expanded: true, content: true);
            return;
        }
        SetView(expanded: false, content: overPet || attention);
    }

    /// <summary>Keep the full view while a menu is open or a message is being written.</summary>
    private bool KeepFullView() =>
        ModelMenu.IsOpen || RecentMenu.IsOpen || _promptMenu.IsOpen || _projectMenu.IsOpen || SourcePicker.IsDropDownOpen || ImageViewerWindow.IsOpen
        || _vm.ComposerText.Trim().Length > 0;

    private void SetView(bool expanded, bool content)
    {
        content |= expanded;
        if (expanded == _vm.IsExpanded && content == _vm.IsContentVisible) return;
        // With only the pet showing, narrow the window to it so the empty space beside it
        // does not take the clicks meant for what is underneath.
        if (!content && _vm.IsContentVisible)
        {
            _contentWidth = Width;
            MinWidth = 0;
            Width = Math.Max(Pet.Bounds.Right + 8, 60);
        }
        else if (content && !_vm.IsContentVisible)
        {
            MinWidth = 520;
            Width = Math.Clamp(_contentWidth > 0 ? _contentWidth : 700, MinWidth, MaxWidth);
        }
        if (expanded)
        {
            _vm.ReplyMaxHeight = FullReplyMaxHeight();
            // A height chosen with the top edge, else fit the conversation.
            var chosen = _host?.Settings.ExpandedReplyHeight ?? 0;
            _vm.ReplyHeight = chosen > 0 ? Math.Min(chosen, _vm.ReplyMaxHeight) : double.NaN;
        }
        _vm.IsContentVisible = content;
        _vm.IsExpanded = expanded;
        Pet.Opacity = expanded ? 0 : 1;
        Pet.IsHitTestVisible = !expanded;
        if (expanded) Dispatcher.UIThread.Post(() => ReplyScroller.ScrollToEnd(), DispatcherPriority.Background);
        else FollowVoice();
    }

    /// <summary>The full view may grow up to the top of the screen.</summary>
    private double FullReplyMaxHeight()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return 520;
        var bottom = Position.Y + Bounds.Height * DesktopScaling;
        var room = (bottom - screen.WorkingArea.Y) / DesktopScaling;
        // Header, status, composer and margins take about this much.
        return Math.Max(200, room - 228);
    }

    /// <summary>In the small view, show the rows being read aloud, or the latest rows while it streams.</summary>
    private void FollowVoice()
    {
        if (!_vm.IsSmallView) return;
        Dispatcher.UIThread.Post(() =>
        {
            var lines = SubtitleText.TextLayout.TextLines;
            if (lines.Count == 0) return;
            var bottom = Math.Max(0, Subtitle.Extent.Height - Subtitle.Viewport.Height);
            if (!_vm.IsReading) { Subtitle.Offset = new Vector(0, bottom); return; }
            // Spread the progress over the lines by length, short lines counting a little more.
            var weights = lines.Select(line => Math.Max(line.Length, 12)).ToList();
            var target = _vm.ReadingProgress * weights.Sum();
            var index = 0;
            for (double sum = 0; index < weights.Count - 1; index++)
            {
                sum += weights[index];
                if (target < sum) break;
            }
            var top = lines.Take(index).Sum(line => line.Height);
            Subtitle.Offset = new Vector(0, Math.Min(top, bottom));
        }, DispatcherPriority.Background);
    }

    private PixelRect ScreenRect(Visual visual)
    {
        var topLeft = visual.PointToScreen(new Point(0, 0));
        var bottomRight = visual.PointToScreen(new Point(visual.Bounds.Width, visual.Bounds.Height));
        return new PixelRect(topLeft, bottomRight);
    }

    private static PixelRect Inflated(PixelRect rect, double fraction)
    {
        var dx = Math.Max(1, (int)Math.Round(rect.Width * fraction));
        var dy = Math.Max(1, (int)Math.Round(rect.Height * fraction));
        return new PixelRect(rect.X - dx, rect.Y - dy, rect.Width + 2 * dx, rect.Height + 2 * dy);
    }

    private void WireResizeGrip(Control grip, bool horizontal, bool vertical)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (_vm.IsLocked || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Double-click the top edge to let the conversation fit its content again.
            if (vertical && e.ClickCount == 2)
            {
                _host.Store.Update(s => s.ExpandedReplyHeight = 0);
                _vm.ReplyHeight = double.NaN;
                e.Handled = true;
                return;
            }
            _resizeStart = new ResizeDrag(this.PointToScreen(e.GetPosition(this)), Bounds.Width,
                FullView.Bounds.Height, horizontal, vertical);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (_resizeStart is not { } drag) return;
            var at = this.PointToScreen(e.GetPosition(this));
            if (drag.Horizontal)
                Width = Math.Clamp(drag.Width + (at.X - drag.Start.X) / DesktopScaling, MinWidth, MaxWidth);
            if (drag.Vertical)
                // Dragging up makes it taller; the bottom edge stays where it is.
                _vm.ReplyHeight = Math.Clamp(drag.Height - (at.Y - drag.Start.Y) / DesktopScaling, 80, FullReplyMaxHeight());
        };
        grip.PointerReleased += (_, e) => EndResize(e.Pointer);
        grip.PointerCaptureLost += (_, _) => EndResize(null);
    }

    private void EndResize(IPointer? pointer)
    {
        if (_resizeStart is not { } drag) return;
        _resizeStart = null;
        pointer?.Capture(null);
        if (drag.Vertical && !double.IsNaN(_vm.ReplyHeight))
            _host.Store.Update(s => s.ExpandedReplyHeight = (int)Math.Round(_vm.ReplyHeight));
        _geometryTimer.Start();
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

    private void BuildRecentMenu(IReadOnlyList<RecentChat> chats, string status)
    {
        _recentItems.Clear();
        if (_vm.IsDesktopChat)
        {
            var attach = new MenuItem { Header = T("Connect to the current desktop chat"), Command = _vm.AttachDesktopCommand };
            _recentItems.Add(attach);
        }
        if (chats.Count == 0)
        {
            _recentItems.Add(new MenuItem { Header = T(status.Length > 0 ? status : "No recent chats"), IsEnabled = false });
            return;
        }
        _recentItems.Add(new MenuItem { Header = T("Recent chats"), IsEnabled = false });
        var projects = new Dictionary<string, MenuItem>();
        foreach (var chat in chats)
        {
            var label = new StackPanel { MaxWidth = 310, Spacing = 2 };
            label.Children.Add(new TextBlock { Text = chat.Title, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
            if (chat.PromptNames.Count > 0)
                label.Children.Add(new TextBlock
                {
                    Text = T("Prompts used · {0}", string.Join(", ", chat.PromptNames)),
                    FontSize = 11, Opacity = 0.75, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                });
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio, IsChecked = chat.IsCurrent };
            ToolTip.SetTip(item, chat.Title);
            item.Click += (_, _) => _vm.OpenRecentChat(chat);
            if (_vm.SelectedProject != null || string.IsNullOrEmpty(chat.Project)) _recentItems.Add(item);
            else
            {
                if (!projects.TryGetValue(chat.Project, out var parent))
                {
                    parent = new MenuItem { Header = chat.Project };
                    projects.Add(chat.Project, parent);
                    _recentItems.Add(parent);
                }
                parent.Items.Add(item);
            }
        }
    }

    private void BuildModelMenu()
    {
        if (ModelMenu is null) return;
        _modelItems.Clear();
        var state = _vm.ModelState;
        if (state.Models.Count == 0)
        {
            _modelItems.Add(new MenuItem { Header = T(_vm.ModelLoadError.Length > 0 ? _vm.ModelLoadError : "Loading models…"), IsEnabled = false });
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
            _modelItems.Add(item);
        }
    }

    // ------------------------------------------------------------------
    // Geometry

    /// <summary>
    /// The window sizes itself to its content; keep its bottom edge where it is so it grows
    /// upward (expanding the reply, a longer reply) instead of running off the screen.
    /// </summary>
    private void KeepBottomEdge(object? sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || e.PreviousSize.Height <= 0 || KeepPosition || !_placed
            || WindowState == WindowState.Minimized) return;
        var delta = (int)Math.Round((e.NewSize.Height - e.PreviousSize.Height) * DesktopScaling);
        if (delta == 0) return;
        var y = Position.Y - delta;
        // Never push the top above the screen it is on.
        if (delta > 0 && (Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
            y = Math.Max(y, Math.Min(screen.WorkingArea.Y, Position.Y));
        Position = new PixelPoint(Position.X, y);
    }

    private void RestoreGeometry()
    {
        var saved = _host.Settings.WindowGeometry;
        var screen = Screens.Primary;
        if (saved is [var x, var y, var w, ..] && Screens.ScreenFromPoint(new PixelPoint(x + 40, y + 40)) is not null)
        {
            Width = Math.Clamp(w / DesktopScaling, MinWidth, MaxWidth);
            // Restore the bottom edge: the saved height can differ from the height now.
            if (saved is [_, _, _, var h, ..] && h > 0 && Bounds.Height > 0)
                y += h - (int)Math.Round(Bounds.Height * DesktopScaling);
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
        // With only the pet showing the window is narrowed; save the width of the views.
        var width = _vm.IsContentVisible || _contentWidth <= 0 ? Bounds.Width : _contentWidth;
        var geometry = new List<int> { Position.X, Position.Y, (int)(width * DesktopScaling), (int)(Bounds.Height * DesktopScaling) };
        if (!geometry.SequenceEqual(_host.Settings.WindowGeometry)) _host.Store.Update(s => s.WindowGeometry = geometry);
    }
}
