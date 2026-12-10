using System.Text.RegularExpressions;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LiveAI.App.Controls;

/// <summary>Raised, bubbling, when the user clicks a picture in the chat; the window opens the viewer.</summary>
public sealed class ImageViewRequestedEventArgs(RoutedEvent routedEvent, IReadOnlyList<Func<Bitmap?>> pictures, int index)
    : RoutedEventArgs(routedEvent)
{
    public IReadOnlyList<Func<Bitmap?>> Pictures { get; } = pictures;
    public int Index { get; } = index;
}

public static class ChatPictures
{
    public static readonly RoutedEvent<ImageViewRequestedEventArgs> ViewRequestedEvent =
        RoutedEvent.Register<Control, ImageViewRequestedEventArgs>("ImageViewRequested", RoutingStrategies.Bubble);

    public static readonly Cursor Hand = new(StandardCursorType.Hand);

    /// <summary>Make <paramref name="control"/> open the viewer on a left click.</summary>
    public static void OpensViewer(Control control, Func<(IReadOnlyList<Func<Bitmap?>> Pictures, int Index)> pictures)
    {
        control.Cursor = Hand;
        var pressed = false;
        // The press is taken here so a text block holding the picture does not start a selection.
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressed = e.GetCurrentPoint(control).Properties.IsLeftButtonPressed;
            if (pressed) e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        control.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (!pressed || e.InitialPressMouseButton != MouseButton.Left) return;
            pressed = false;
            var (list, index) = pictures();
            if (list.Count == 0) return;
            control.RaiseEvent(new ImageViewRequestedEventArgs(ViewRequestedEvent, list, index));
            e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }
}

/// <summary>Small thumbnails, in one row, of the pictures sent with a prompt, given as data URLs.</summary>
public sealed partial class PictureStrip : ScrollViewer
{
    public static readonly StyledProperty<IReadOnlyList<string>?> SourcesProperty =
        AvaloniaProperty.Register<PictureStrip, IReadOnlyList<string>?>(nameof(Sources));

    /// <summary>When set, each thumbnail gets a remove button that runs this with the picture's index.</summary>
    public static readonly StyledProperty<ICommand?> RemoveCommandProperty =
        AvaloniaProperty.Register<PictureStrip, ICommand?>(nameof(RemoveCommand));

    private static readonly IBrush RemoveBackground = new SolidColorBrush(Color.Parse("#E62A3350"));
    private const int ThumbnailHeight = 120; // pixels decoded; shown at 56 or less
    // Prompts are drawn again whenever the conversation is reloaded; decode each picture once.
    private static readonly Dictionary<string, Bitmap> Thumbnails = new();
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 6 };

    public PictureStrip()
    {
        IsVisible = false;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Margin = new Thickness(0, 0, 0, 6);
        Content = _row;
    }

    public IReadOnlyList<string>? Sources { get => GetValue(SourcesProperty); set => SetValue(SourcesProperty, value); }
    public ICommand? RemoveCommand { get => GetValue(RemoveCommandProperty); set => SetValue(RemoveCommandProperty, value); }

    [GeneratedRegex(@"^data:image/[a-z+.-]+;base64,(.+)$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DataUrl();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourcesProperty && change.Property != RemoveCommandProperty) return;
        _row.Children.Clear();
        // Room above and to the right for the remove buttons, which overlap the corner.
        _row.Margin = RemoveCommand is null ? default : new Thickness(0, 8, 8, 0);
        var sources = (Sources ?? []).Where(s => Thumbnail(s) is not null).ToList();
        IReadOnlyList<Func<Bitmap?>> full = sources.Select(s => (Func<Bitmap?>)(() => Decode(s, null))).ToList();
        for (var i = 0; i < sources.Count; i++)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                BorderBrush = new SolidColorBrush(Color.Parse("#405A78B4")),
                BorderThickness = new Thickness(1),
                Child = new Image
                {
                    Source = Thumbnail(sources[i]),
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = 96,
                    MaxHeight = 56,
                },
            };
            var index = i;
            ChatPictures.OpensViewer(border, () => (full, index));
            if (RemoveCommand is not { } remove) { _row.Children.Add(border); continue; }
            var close = new Button
            {
                Width = 20, Height = 20, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Background = RemoveBackground,
                BorderBrush = new SolidColorBrush(Color.Parse("#665A78B4")),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -8, -8, 0),
                Command = remove,
                CommandParameter = index,
                Content = new PathIcon
                {
                    Data = Geometry.Parse("M6.4 5 12 10.6 17.6 5 19 6.4 13.4 12 19 17.6 17.6 19 12 13.4 6.4 19 5 17.6 10.6 12 5 6.4z"),
                    Width = 9, Height = 9, Foreground = Brushes.White,
                },
            };
            ToolTip.SetTip(close, LiveAI.Core.Localization.Localizer.T("Remove this screenshot"));
            _row.Children.Add(new Panel { Children = { border, close } });
        }
        IsVisible = _row.Children.Count > 0;
    }

    private static Bitmap? Thumbnail(string source)
    {
        if (Thumbnails.TryGetValue(source, out var cached)) return cached;
        if (Decode(source, ThumbnailHeight) is not { } bitmap) return null;
        // Old bitmaps may still be on screen, so they are left to the collector, not disposed.
        if (Thumbnails.Count >= 48) Thumbnails.Clear();
        return Thumbnails[source] = bitmap;
    }

    private static Bitmap? Decode(string source, int? height)
    {
        if (DataUrl().Match(source) is not { Success: true } data) return null;
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(data.Groups[1].Value));
            return height is { } h ? Bitmap.DecodeToHeight(stream, h) : new Bitmap(stream);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
