using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Views;

/// <summary>
/// Shows chat pictures over the whole screen: the wheel zooms at the pointer, dragging pans,
/// a double click switches between fitting the screen and actual size, the arrow keys go
/// through the pictures, and Esc or a click beside the picture closes it.
/// </summary>
public sealed class ImageViewerWindow : Window
{
    private const double MinScale = 0.05, MaxScale = 16, WheelStep = 1.2;

    private readonly IReadOnlyList<Func<Bitmap?>> _pictures;
    private readonly Bitmap?[] _loaded;
    private readonly Canvas _stage = new() { Background = Brushes.Transparent, ClipToBounds = true };
    private readonly Image _image = new() { Stretch = Stretch.Fill, RenderTransformOrigin = RelativePoint.TopLeft };
    private readonly TextBlock _zoomLabel = new() { MinWidth = 48, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _counter = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) };
    private readonly TextBlock _missing = new()
    {
        Text = T("The picture could not be shown"),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
    };
    private readonly Button _previous, _next;
    private int _index;
    private double _scale = 1;
    private Point _offset;
    private Point? _dragFrom;
    private bool _dragged;
    private bool _fitted = true;

    /// <summary>Whether a viewer is open; the overlay stays as it is meanwhile.</summary>
    public static bool IsOpen { get; private set; }

    public ImageViewerWindow(IReadOnlyList<Func<Bitmap?>> pictures, int index)
    {
        _pictures = pictures;
        _loaded = new Bitmap?[pictures.Count];
        _index = Math.Clamp(index, 0, Math.Max(0, pictures.Count - 1));

        Title = T("Picture");
        WindowDecorations = WindowDecorations.None;
        Background = new SolidColorBrush(Color.Parse("#E6040814"));
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        FontSize = 13;
        Foreground = Brushes.White;

        _stage.Children.Add(_image);

        _previous = ToolButton("M15.4 7.4 14 6l-6 6 6 6 1.4-1.4L10.8 12z", T("Previous picture"), () => Show(_index - 1));
        _next = ToolButton("M8.6 16.6 10 18l6-6-6-6-1.4 1.4 4.6 4.6z", T("Next picture"), () => Show(_index + 1));
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Children =
            {
                _previous, _counter, _next, Separator(),
                ToolButton("M5 11h14v2H5z", T("Zoom out"), () => ZoomAtCenter(1 / WheelStep)),
                _zoomLabel,
                ToolButton("M11 5h2v6h6v2h-6v6h-2v-6H5v-2h6z", T("Zoom in"), () => ZoomAtCenter(WheelStep)),
                Separator(),
                ToolButton("M4 4h6v2H6v4H4z M14 4h6v6h-2V6h-4z M4 14h2v4h4v2H4z M18 14h2v6h-6v-2h4z", T("Fit to screen"), Fit),
                ToolButton("M5 7h2v10H5z M10 9h2v2h-2z M10 13h2v2h-2z M15 7h2v10h-2z", T("Actual size"), () => SetScale(1, StageCenter())),
                Separator(),
                ToolButton("M6.4 5 12 10.6 17.6 5 19 6.4 13.4 12 19 17.6 17.6 19 12 13.4 6.4 19 5 17.6 10.6 12 5 6.4z", T("Close"), Close),
            },
        };
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F0111C42")),
            BorderBrush = new SolidColorBrush(Color.Parse("#405A78B4")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(8, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 24),
            Child = toolbar,
        };
        Content = new Panel { Children = { _stage, _missing, bar } };

        _stage.PointerPressed += OnPressed;
        _stage.PointerMoved += OnMoved;
        _stage.PointerReleased += OnReleased;
        _stage.PointerWheelChanged += (_, e) =>
        {
            SetScale(_scale * Math.Pow(WheelStep, e.Delta.Y), e.GetPosition(_stage));
            e.Handled = true;
        };
        _stage.DoubleTapped += (_, e) =>
        {
            if (_fitted) SetScale(1, e.GetPosition(_stage)); else Fit();
        };
        _stage.SizeChanged += (_, _) => { if (_fitted) Fit(); };
    }

    /// <summary>Open the viewer over the screen <paramref name="owner"/> is on.</summary>
    public static void Open(Window owner, IReadOnlyList<Func<Bitmap?>> pictures, int index)
    {
        if (pictures.Count == 0) return;
        var viewer = new ImageViewerWindow(pictures, index);
        if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
        {
            var area = screen.WorkingArea;
            viewer.Position = area.Position;
            viewer.Width = area.Width / screen.Scaling;
            viewer.Height = area.Height / screen.Scaling;
        }
        else viewer.WindowState = WindowState.Maximized;
        IsOpen = true;
        viewer.Closed += (_, _) => IsOpen = false;
        viewer.Show(owner);
        viewer.Activate();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Show(_index);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left or Key.PageUp: Show(_index - 1); break;
            case Key.Right or Key.PageDown or Key.Space: Show(_index + 1); break;
            case Key.OemPlus or Key.Add: ZoomAtCenter(WheelStep); break;
            case Key.OemMinus or Key.Subtract: ZoomAtCenter(1 / WheelStep); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            case Key.D1 or Key.NumPad1: SetScale(1, StageCenter()); break;
            default: return;
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------

    private void Show(int index)
    {
        if (index < 0 || index >= _pictures.Count) return;
        _index = index;
        var bitmap = _loaded[index] ??= Load(_pictures[index]);
        _image.Source = bitmap;
        _image.IsVisible = bitmap is not null;
        _missing.IsVisible = bitmap is null;
        if (bitmap is not null)
        {
            var size = Natural(bitmap);
            _image.Width = size.Width;
            _image.Height = size.Height;
        }
        var several = _pictures.Count > 1;
        _previous.IsVisible = _next.IsVisible = _counter.IsVisible = several;
        _previous.IsEnabled = index > 0;
        _next.IsEnabled = index < _pictures.Count - 1;
        _counter.Text = $"{index + 1} / {_pictures.Count}";
        Fit();
    }

    private static Bitmap? Load(Func<Bitmap?> load)
    {
        try { return load(); }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private void Fit()
    {
        if (_image.Source is not Bitmap bitmap || _stage.Bounds.Width <= 0) { UpdateZoomLabel(); return; }
        var room = new Size(Math.Max(1, _stage.Bounds.Width - 80), Math.Max(1, _stage.Bounds.Height - 160));
        var size = Natural(bitmap);
        _scale = Math.Min(1, Math.Min(room.Width / size.Width, room.Height / size.Height));
        _offset = new Point((_stage.Bounds.Width - size.Width * _scale) / 2,
                            (_stage.Bounds.Height - 56 - size.Height * _scale) / 2);
        _fitted = true;
        Apply();
    }

    private Point StageCenter() => new(_stage.Bounds.Width / 2, _stage.Bounds.Height / 2);

    private void ZoomAtCenter(double factor) => SetScale(_scale * factor, StageCenter());

    /// <summary>Zoom so the point of the picture under <paramref name="at"/> stays there.</summary>
    private void SetScale(double scale, Point at)
    {
        if (_image.Source is null) return;
        scale = Math.Clamp(scale, MinScale, MaxScale);
        var ratio = scale / _scale;
        _offset = new Point(at.X - (at.X - _offset.X) * ratio, at.Y - (at.Y - _offset.Y) * ratio);
        _scale = scale;
        _fitted = false;
        Apply();
    }

    private void Apply()
    {
        // Smooth filtering when shrinking or slightly enlarging; from twice the size up the
        // pixels are shown as squares, to look at details of a screenshot.
        RenderOptions.SetBitmapInterpolationMode(_image,
            _scale >= 2 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
        // Whole screen pixels for the picture's corner keep a 100% view from smearing between pixels.
        _offset = new Point(Math.Round(_offset.X * RenderScaling) / RenderScaling, Math.Round(_offset.Y * RenderScaling) / RenderScaling);
        _image.RenderTransform = new MatrixTransform(Matrix.CreateScale(_scale, _scale) * Matrix.CreateTranslation(_offset.X, _offset.Y));
        UpdateZoomLabel();
    }

    private void UpdateZoomLabel() => _zoomLabel.Text = $"{Math.Round(_scale * 100)}%";

    private bool OverPicture(Point at) =>
        _image.Source is Bitmap bitmap
        && new Rect(_offset, Natural(bitmap) * _scale).Contains(at);

    /// <summary>
    /// The picture's size with one of its pixels on one screen pixel, so 100% is sharp also
    /// when Windows scales the display.
    /// </summary>
    private Size Natural(Bitmap bitmap) =>
        new(bitmap.PixelSize.Width / RenderScaling, bitmap.PixelSize.Height / RenderScaling);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_stage).Properties.IsLeftButtonPressed) return;
        _dragFrom = e.GetPosition(_stage);
        _dragged = false;
        e.Pointer.Capture(_stage);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var at = e.GetPosition(_stage);
        _stage.Cursor = _dragFrom is not null ? new Cursor(StandardCursorType.SizeAll)
            : OverPicture(at) ? new Cursor(StandardCursorType.Hand) : null;
        if (_dragFrom is not { } from) return;
        var delta = at - from;
        if (!_dragged && Math.Abs(delta.X) + Math.Abs(delta.Y) < 3) return;
        _dragged = true;
        _offset += delta;
        _dragFrom = at;
        _fitted = false;
        Apply();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var from = _dragFrom;
        _dragFrom = null;
        e.Pointer.Capture(null);
        // A click beside the picture closes the viewer, as a click on a backdrop does.
        if (from is { } at && !_dragged && !OverPicture(at)) Close();
    }

    private static Button ToolButton(string geometry, string tip, Action click)
    {
        var button = new Button
        {
            Classes = { "icon" },
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            Content = new PathIcon { Data = Geometry.Parse(geometry), Width = 16, Height = 16 },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private static Border Separator() =>
        new() { Width = 1, Height = 18, Margin = new Thickness(6, 0), Background = new SolidColorBrush(Color.Parse("#405A78B4")) };
}
