using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LiveAI.App.Controls;

/// <summary>Thumbnails of the pictures sent with a prompt, given as data URLs.</summary>
public sealed partial class PictureStrip : WrapPanel
{
    public static readonly StyledProperty<IReadOnlyList<string>?> SourcesProperty =
        AvaloniaProperty.Register<PictureStrip, IReadOnlyList<string>?>(nameof(Sources));

    private const int ThumbnailHeight = 280; // pixels decoded; shown at half that or less
    // Prompts are drawn again whenever the conversation is reloaded; decode each picture once.
    private static readonly Dictionary<string, Bitmap> Thumbnails = new();

    public PictureStrip()
    {
        IsVisible = false;
    }

    public IReadOnlyList<string>? Sources { get => GetValue(SourcesProperty); set => SetValue(SourcesProperty, value); }

    [GeneratedRegex(@"^data:image/[a-z+.-]+;base64,(.+)$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DataUrl();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourcesProperty) return;
        Children.Clear();
        foreach (var source in Sources ?? [])
        {
            if (Thumbnail(source) is not { } bitmap) continue;
            Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Margin = new Thickness(6, 0, 0, 6),
                Child = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = 240,
                    MaxHeight = 140,
                    HorizontalAlignment = HorizontalAlignment.Right,
                },
            });
        }
        IsVisible = Children.Count > 0;
    }

    private static Bitmap? Thumbnail(string source)
    {
        if (Thumbnails.TryGetValue(source, out var cached)) return cached;
        if (DataUrl().Match(source) is not { Success: true } data) return null;
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(data.Groups[1].Value));
            var bitmap = Bitmap.DecodeToHeight(stream, ThumbnailHeight);
            // Old bitmaps may still be on screen, so they are left to the collector, not disposed.
            if (Thumbnails.Count >= 48) Thumbnails.Clear();
            return Thumbnails[source] = bitmap;
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
