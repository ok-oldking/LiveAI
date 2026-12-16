using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using static LiveAI.Core.Localization.Localizer;
using Avalonia.VisualTree;

namespace LiveAI.App.Controls;

/// <summary>
/// Renders the reply as native controls. The browser and desktop backends supply
/// a small, safe subset (paragraphs, headings, lists, code, quotes, tables, links), so a
/// tolerant tag reader is enough; anything else is shown as its text.
/// </summary>
public sealed partial class ReplyView : StackPanel
{
    public static readonly StyledProperty<string?> HtmlProperty = AvaloniaProperty.Register<ReplyView, string?>(nameof(Html));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ReplyView, string?>(nameof(Text));
    public static readonly StyledProperty<bool> IsCodexProperty = AvaloniaProperty.Register<ReplyView, bool>(nameof(IsCodex));
    public bool IsCodex { get => GetValue(IsCodexProperty); set => SetValue(IsCodexProperty, value); }
    /// <summary>Raised, bubbling, when the user clicks a link in the reply; the host opens it.</summary>
    public static readonly RoutedEvent<LinkClickedEventArgs> LinkClickedEvent =
        RoutedEvent.Register<ReplyView, LinkClickedEventArgs>(nameof(LinkClicked), RoutingStrategies.Bubble);

    private static readonly FontFamily Monospace = new("Cascadia Mono, Consolas, monospace");
    private static readonly IBrush CodeBackground = new SolidColorBrush(Color.Parse("#B3050A1C"));
    private static readonly IBrush InlineCodeBackground = new SolidColorBrush(Color.Parse("#33466CB4"));
    private static readonly IBrush RuleBrush = new SolidColorBrush(Color.Parse("#335A78B4"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#4CC9F0"));
    private static readonly IBrush QuoteBrush = new SolidColorBrush(Color.Parse("#93A3C8"));
    private static readonly HashSet<string> VoidTags = ["br", "hr", "img", "input", "meta", "link", "source", "wbr"];
    private static readonly HashSet<string> BlockTags =
        ["p", "div", "section", "article", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "pre", "blockquote",
         "table", "thead", "tbody", "tfoot", "tr", "hr", "figure", "figcaption", "details", "summary", "dl", "dt", "dd", "img"];
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    // The reply is rendered again on every update while it streams; decode each image once.
    private static readonly Dictionary<string, Bitmap> Images = new();

    private string _rendered = "";

    public ReplyView()
    {
        Spacing = 8;
    }

    public string? Html { get => GetValue(HtmlProperty); set => SetValue(HtmlProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public event EventHandler<LinkClickedEventArgs>? LinkClicked
    {
        add => AddHandler(LinkClickedEvent, value);
        remove => RemoveHandler(LinkClickedEvent, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCodexProperty) _rendered = "";
        if (change.Property == HtmlProperty || change.Property == TextProperty || change.Property == IsCodexProperty) Render();
    }

    private void Render()
    {
        var html = Html ?? "";
        var key = html.Length > 0 ? "h:" + html : "t:" + (Text ?? "");
        if (key == _rendered) return;
        _rendered = key;
        Children.Clear();
        if (html.Length > 0) RenderBlocks(Parse(html).Children, Children);
        else RenderPlainText(Text ?? "");
    }

    private void RenderPlainText(string text)
    {
        foreach (var paragraph in BlankLines().Split(text.Trim()))
        {
            if (paragraph.Length == 0) continue;
            Children.Add(Paragraph([new Run(paragraph)]));
        }
    }

    // ------------------------------------------------------------------
    // Parsing

    private sealed class Node(string tag, Dictionary<string, string>? attributes = null, string? text = null)
    {
        public string Tag { get; } = tag;
        public Dictionary<string, string> Attributes { get; } = attributes ?? [];
        public string? Text { get; } = text;
        public List<Node> Children { get; } = [];
        public bool IsText => Text is not null;
        public bool IsBlock => BlockTags.Contains(Tag);
    }

    [GeneratedRegex(@"<!--.*?-->|<(/?)([a-zA-Z][a-zA-Z0-9]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|([^<]+|<)", RegexOptions.Singleline)]
    private static partial Regex Tokens();

    [GeneratedRegex(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*(?:=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+)))?")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static Node Parse(string html)
    {
        var root = new Node("#root");
        var stack = new Stack<Node>();
        stack.Push(root);
        foreach (Match match in Tokens().Matches(html))
        {
            if (match.Groups[4].Success)
            {
                stack.Peek().Children.Add(new Node("#text", text: WebUtility.HtmlDecode(match.Groups[4].Value)));
                continue;
            }
            if (!match.Groups[2].Success) continue; // comment
            var tag = match.Groups[2].Value.ToLowerInvariant();
            if (match.Groups[1].Value == "/")
            {
                if (stack.Any(n => n.Tag == tag))
                    while (stack.Count > 1 && stack.Pop().Tag != tag) { }
                continue;
            }
            var attributes = new Dictionary<string, string>();
            foreach (Match attribute in Attribute().Matches(match.Groups[3].Value))
            {
                var value = attribute.Groups[2].Success ? attribute.Groups[2].Value
                    : attribute.Groups[3].Success ? attribute.Groups[3].Value : attribute.Groups[4].Value;
                attributes[attribute.Groups[1].Value.ToLowerInvariant()] = WebUtility.HtmlDecode(value);
            }
            // A new list item or paragraph closes the open one, as browsers do.
            if (tag is "li" or "p" or "tr" or "td" or "th")
            {
                var closes = tag switch { "li" => new[] { "li" }, "tr" => ["tr", "td", "th"], "td" or "th" => ["td", "th"], _ => ["p"] };
                if (closes.Contains(stack.Peek().Tag)) stack.Pop();
                if (tag == "tr" && closes.Contains(stack.Peek().Tag)) stack.Pop();
            }
            var node = new Node(tag, attributes);
            stack.Peek().Children.Add(node);
            if (!VoidTags.Contains(tag) && !match.Groups[3].Value.TrimEnd().EndsWith('/')) stack.Push(node);
        }
        return root;
    }

    // ------------------------------------------------------------------
    // Blocks

    private void RenderBlocks(IEnumerable<Node> nodes, Avalonia.Controls.Controls target)
    {
        var pending = new List<Inline>();
        void Flush()
        {
            TrimInlines(pending);
            if (pending.Count > 0) target.Add(Paragraph(pending.ToList()));
            pending.Clear();
        }
        foreach (var node in nodes)
        {
            if (!node.IsText && node.IsBlock)
            {
                Flush();
                var block = RenderBlock(node);
                if (block is not null) target.Add(block);
            }
            else AddInlines(node, pending, InlineStyle.Normal);
        }
        Flush();
    }

    private Control? RenderBlock(Node node)
    {
        if (IsCodex && node.Attributes.TryGetValue("data-codex-card", out var kind)) return CodexCard(node, kind);
        if (node.Attributes.GetValueOrDefault("data-live-gpt-chart") == "bar") return BarChart(node);
        switch (node.Tag)
        {
            case "img":
                return Picture(node);
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
            {
                var size = node.Tag switch { "h1" => 21.0, "h2" => 19.0, "h3" => 17.0, _ => 15.5 };
                var heading = Paragraph(CollectInlines(node.Children, InlineStyle.Normal with { Bold = true }));
                heading.FontSize = IsCodex ? node.Tag switch { "h1" => 20, "h2" or "h3" => 17.33, _ => 15 } : size;
                if (IsCodex) heading.LineHeight = 25;
                heading.Margin = new Thickness(0, 4, 0, 0);
                return heading;
            }
            case "hr":
                return new Border { Height = 1, Background = RuleBrush, Margin = new Thickness(0, 4) };
            case "pre":
                return CodeBlock(node);
            case "blockquote":
            {
                var inner = new StackPanel { Spacing = 6 };
                RenderBlocks(node.Children, inner.Children);
                foreach (var child in inner.Children.OfType<TextBlock>()) child.Foreground = QuoteBrush;
                return new Border
                {
                    BorderBrush = AccentBrush, BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(12, 2, 0, 2), Child = inner,
                };
            }
            case "ul" or "ol":
                return List(node);
            case "table":
                return Table(node);
            case "div" when node.Attributes.GetValueOrDefault("class") == "live-gpt-caption":
            {
                var caption = Paragraph(CollectInlines(node.Children, InlineStyle.Normal));
                caption.Foreground = QuoteBrush;
                caption.FontSize = 12;
                caption.LineHeight = 18;
                return caption;
            }
            default:
            {
                var panel = new StackPanel { Spacing = 8 };
                RenderBlocks(node.Children, panel.Children);
                return panel.Children.Count switch { 0 => null, 1 => Detach(panel), _ => panel };
            }
        }
    }

    private static Control Detach(StackPanel panel)
    {
        var only = panel.Children[0];
        panel.Children.Clear();
        return only;
    }

    private Control CodeBlock(Node node)
    {
        var text = new StringBuilder();
        AppendText(node, text);
        var language = node.Attributes.GetValueOrDefault("data-live-gpt-language")
                       ?? node.Attributes.GetValueOrDefault("data-language", "");
        // Markdown fences carry their language on the nested code element.
        if (language.Length == 0 && node.Children.FirstOrDefault(c => c.Tag == "code") is { } inner &&
            inner.Attributes.GetValueOrDefault("class") is { } name && name.StartsWith("language-", StringComparison.Ordinal))
            language = name["language-".Length..];
        var source = text.ToString().TrimEnd('\n');
        if (IsCodex) return CodexCode(node, language, source);
        var code = new SelectableTextBlock
        {
            Text = source,
            FontFamily = Monospace,
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
        };
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = code,
        };
        var copy = CopyButton(source);
        Grid.SetColumn(copy, 1);
        Control content;
        if (language.Length > 0)
        {
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock { Text = language, FontSize = 11, Foreground = QuoteBrush, VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(copy);
            content = new StackPanel { Spacing = 4, Children = { header, scroller } };
        }
        else
        {
            // No label to show: an empty header row would leave a blank line above the code,
            // so the copy button sits beside the code's first line instead.
            copy.VerticalAlignment = VerticalAlignment.Top;
            copy.Margin = new Thickness(8, -4, -6, -4);
            content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { scroller, copy } };
        }
        return new Border { Background = CodeBackground, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10), Child = content };
    }

    private static readonly Geometry CheckGeometry = Geometry.Parse("M9 16.2 4.8 12l-1.4 1.4L9 19 21 7l-1.4-1.4z");

    private static Button CopyButton(string text)
    {
        var copyGeometry = Application.Current?.FindResource("IconCopy") as Geometry;
        var icon = new PathIcon { Data = copyGeometry, Width = 13, Height = 13 };
        var button = new Button
        {
            Classes = { "icon" },
            Width = 26, Height = 26, Margin = new Thickness(0, -4, -6, 0),
            Content = icon,
        };
        ToolTip.SetTip(button, T("Copy code"));
        Avalonia.Automation.AutomationProperties.SetName(button, T("Copy code"));
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(text);
            icon.Data = CheckGeometry;
            ToolTip.SetTip(button, T("Copied"));
            DispatcherTimer.RunOnce(() => { icon.Data = copyGeometry; ToolTip.SetTip(button, T("Copy code")); }, TimeSpan.FromSeconds(1.5));
        };
        return button;
    }

    private Control List(Node node)
    {
        var ordered = node.Tag == "ol";
        var number = int.TryParse(node.Attributes.GetValueOrDefault("start"), out var start) ? start : 1;
        var panel = new StackPanel { Spacing = IsCodex ? 1 : 4 };
        foreach (var item in node.Children)
        {
            if (item.IsText && string.IsNullOrWhiteSpace(item.Text)) continue;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*") };
            var marker = new TextBlock
            {
                Text = ordered ? $"{number++}." : "•",
                Foreground = IsCodex ? Brushes.White : AccentBrush,
                HorizontalAlignment = IsCodex ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                FontWeight = ordered ? FontWeight.SemiBold : FontWeight.Normal,
            };
            var body = new StackPanel { Spacing = 4 };
            RenderBlocks(item.Tag == "li" ? item.Children : [item], body.Children);
            Grid.SetColumn(body, 1);
            grid.Children.Add(marker);
            grid.Children.Add(body);
            panel.Children.Add(grid);
        }
        return panel;
    }

    private Control Table(Node node)
    {
        var rows = new List<Node>();
        void FindRows(Node parent)
        {
            foreach (var child in parent.Children)
                if (child.Tag == "tr") rows.Add(child);
                else if (child.Tag is "thead" or "tbody" or "tfoot") FindRows(child);
        }
        FindRows(node);
        // A table holding nothing but pictures is an image gallery: show it as a row of thumbnails.
        if (Contains(node, "img") && TextOf(node).Length == 0) return Gallery(node);
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Children.Count(c => c.Tag is "td" or "th"));
        var grid = new Grid();
        var fit = IsCodex && columns <= 4;
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(fit ? GridLength.Star : GridLength.Auto));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var column = 0;
            foreach (var cell in rows[r].Children.Where(c => c.Tag is "td" or "th"))
            {
                var header = cell.Tag == "th";
                Control content;
                if (Contains(cell, "img") || HasBlocks(cell))
                {
                    // Image galleries and stat cards arrive as tables of blocks.
                    var stack = new StackPanel { Spacing = 4 };
                    RenderBlocks(cell.Children, stack.Children);
                    content = stack;
                }
                else content = Paragraph(CollectInlines(cell.Children, InlineStyle.Normal with { Bold = header }));
                if (IsCodex && content is TextBlock label)
                {
                    label.FontSize = 12;
                    label.LineHeight = 18;
                }
                if (cell.Attributes.GetValueOrDefault("align") is "right" or "center" && content is TextBlock aligned)
                    aligned.TextAlignment = cell.Attributes["align"] == "right" ? TextAlignment.Right : TextAlignment.Center;
                var border = new Border
                {
                    BorderBrush = IsCodex ? CodexRule : RuleBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = IsCodex ? new Thickness(0, header ? 6 : 10, 12, header ? 6 : 10) : new Thickness(0, 5, 18, 5),
                    Child = content,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, column++);
                grid.Children.Add(border);
            }
        }
        if (fit) return grid;
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = grid,
        };
    }

    private static bool Contains(Node node, string tag) =>
        node.Children.Any(child => child.Tag == tag || Contains(child, tag));

    /// <summary>Block content beyond a single paragraph, such as a stat card's caption and figure.</summary>
    private static bool HasBlocks(Node cell)
    {
        var blocks = cell.Children.Where(c => !c.IsText && c.IsBlock).ToList();
        return blocks.Count > 1 || blocks.Any(b => b.Tag != "p");
    }

    private static Control Gallery(Node node)
    {
        var images = new List<Node>();
        void Find(Node parent)
        {
            foreach (var child in parent.Children)
                if (child.Tag == "img") images.Add(child);
                else Find(child);
        }
        Find(node);
        var panel = new WrapPanel();
        foreach (var image in images)
        {
            var picture = Picture(image);
            picture.MaxWidth = 300;
            picture.MaxHeight = 200;
            picture.Margin = new Thickness(0, 0, 8, 8);
            if (picture is Panel { Children: [_, Image inner] }) { inner.MaxWidth = 300; inner.MaxHeight = 200; }
            panel.Children.Add(picture);
        }
        return panel;
    }

    // ------------------------------------------------------------------
    // Images and charts

    [GeneratedRegex(@"^data:image/(?:png|jpe?g|gif|webp|bmp);base64,(.+)$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RasterDataUrl();

    private static Control Picture(Node node)
    {
        var source = node.Attributes.GetValueOrDefault("src", "");
        var alt = node.Attributes.GetValueOrDefault("alt", "");
        var placeholder = new TextBlock { Text = $"[{(alt.Length > 0 ? alt : "image")}]", FontStyle = FontStyle.Italic, Foreground = QuoteBrush };
        var image = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        // Charts arrive drawn at several times their size and are shrunk to it here.
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        if (int.TryParse(node.Attributes.GetValueOrDefault("width"), out var width) && width > 0) image.MaxWidth = width;
        if (int.TryParse(node.Attributes.GetValueOrDefault("height"), out var height) && height > 0) image.MaxHeight = height;
        if (alt.Length > 0) Avalonia.Automation.AutomationProperties.SetName(image, alt);
        ChatPictures.OpensViewer(image, () => ReplyPictures(image));

        if (Images.TryGetValue(source, out var cached)) { image.Source = cached; return image; }
        if (RasterDataUrl().Match(source) is { Success: true } data)
        {
            try
            {
                image.Source = Remember(source, new Bitmap(new MemoryStream(Convert.FromBase64String(data.Groups[1].Value))));
                return image;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return placeholder;
            }
        }
        if (Uri.TryCreate(source, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            var panel = new Panel();
            panel.Children.Add(placeholder);
            panel.Children.Add(image);
            _ = LoadAsync(url, source, image, placeholder);
            return panel;
        }
        return placeholder;
    }

    /// <summary>The pictures of the reply <paramref name="clicked"/> is in, to go through in the viewer.</summary>
    private static (IReadOnlyList<Func<Bitmap?>> Pictures, int Index) ReplyPictures(Image clicked)
    {
        if (clicked.Source is not Bitmap) return ([], 0);
        Visual root = clicked.FindAncestorOfType<ReplyView>() ?? (Visual)clicked;
        var images = root.GetVisualDescendants().OfType<Image>().Where(i => i.Source is Bitmap).ToList();
        if (!images.Contains(clicked)) images = [clicked];
        var pictures = images.Select(i => { var bitmap = (Bitmap)i.Source!; return (Func<Bitmap?>)(() => bitmap); }).ToList();
        return (pictures, images.IndexOf(clicked));
    }

    private static async Task LoadAsync(Uri url, string key, Image image, Control placeholder)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!Images.TryGetValue(key, out var bitmap))
                    bitmap = Remember(key, new Bitmap(new MemoryStream(bytes)));
                image.Source = bitmap;
                placeholder.IsVisible = false;
            });
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or ArgumentException
                                          or InvalidOperationException or NotSupportedException)
        {
            // Keep the placeholder: the image needs the site's sign-in or is gone.
        }
    }

    private static Bitmap Remember(string key, Bitmap bitmap)
    {
        // Old bitmaps may still be on screen, so they are left to the collector, not disposed.
        if (Images.Count >= 32) Images.Clear();
        Images[key] = bitmap;
        return bitmap;
    }

    [GeneratedRegex(@"rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,\s/]+([\d.]+%?))?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssRgb();

    private static IBrush BarBrush(string? css)
    {
        if (string.IsNullOrWhiteSpace(css)) return AccentBrush;
        if (CssRgb().Match(css) is { Success: true } rgb)
        {
            static byte Channel(string value) => (byte)Math.Clamp(Math.Round(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)), 0, 255);
            var alpha = rgb.Groups[4].Success
                ? rgb.Groups[4].Value.EndsWith('%')
                    ? double.Parse(rgb.Groups[4].Value.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture) / 100
                    : double.Parse(rgb.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture)
                : 1;
            return new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(Math.Round(alpha * 255), 0, 255),
                Channel(rgb.Groups[1].Value), Channel(rgb.Groups[2].Value), Channel(rgb.Groups[3].Value)));
        }
        return Color.TryParse(css.Trim(), out var color) ? new SolidColorBrush(color) : AccentBrush;
    }

    private static string TextOf(Node node)
    {
        var text = new StringBuilder();
        AppendText(node, text);
        return Whitespace().Replace(text.ToString(), " ").Trim();
    }

    /// <summary>A bar chart the page script read from the site's HTML bars.</summary>
    private static Control BarChart(Node node)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var child in node.Children)
        {
            if (child.IsText) continue;
            if (child.Attributes.ContainsKey("data-live-gpt-chart-title"))
                panel.Children.Add(new TextBlock { Text = TextOf(child), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            else if (child.Attributes.ContainsKey("data-live-gpt-chart-caption"))
                panel.Children.Add(new TextBlock { Text = TextOf(child), Foreground = QuoteBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            else if (child.Attributes.ContainsKey("data-live-gpt-bar-item"))
            {
                var label = child.Children.FirstOrDefault(c => c.Attributes.ContainsKey("data-live-gpt-bar-label"));
                var value = child.Children.FirstOrDefault(c => c.Attributes.ContainsKey("data-live-gpt-bar-value"));
                var percent = double.TryParse(child.Attributes.GetValueOrDefault("data-live-gpt-bar-percent"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p)
                    ? Math.Clamp(p, 0, 100) : 0;

                var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                heading.Children.Add(new TextBlock { Text = label is null ? "" : TextOf(label), TextWrapping = TextWrapping.Wrap });
                var number = new TextBlock { Text = value is null ? "" : TextOf(value), Foreground = QuoteBrush, Margin = new Thickness(12, 0, 0, 0) };
                Grid.SetColumn(number, 1);
                heading.Children.Add(number);

                var track = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions($"{percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}*,{(100 - percent).ToString(System.Globalization.CultureInfo.InvariantCulture)}*"),
                    Height = 8,
                    Background = RuleBrush,
                    ClipToBounds = true,
                };
                track.Children.Add(new Border { Background = BarBrush(child.Attributes.GetValueOrDefault("data-live-gpt-bar-color")), CornerRadius = new CornerRadius(4) });

                var item = new StackPanel { Spacing = 3 };
                item.Children.Add(heading);
                item.Children.Add(new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = track });
                panel.Children.Add(item);
            }
        }
        return panel;
    }

    // ------------------------------------------------------------------
    // Inlines

    private sealed record InlineStyle(bool Bold, bool Italic, bool Code, bool Link, bool Strike, string? Href = null)
    {
        public static InlineStyle Normal { get; } = new(false, false, false, false, false);
    }

    /// <summary>The text of a link, carrying the web address it opens.</summary>
    private sealed class LinkRun(string text, string url) : Run(text)
    {
        public string Url { get; } = url;
    }

    private static string? WebUrl(string? href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url.AbsoluteUri : null;

    private List<Inline> CollectInlines(IEnumerable<Node> nodes, InlineStyle style)
    {
        var inlines = new List<Inline>();
        foreach (var node in nodes) AddInlines(node, inlines, style);
        TrimInlines(inlines);
        return inlines;
    }

    private void AddInlines(Node node, List<Inline> inlines, InlineStyle style)
    {
        if (node.IsText)
        {
            var text = Whitespace().Replace(node.Text!, " ");
            if (text.Length == 0) return;
            if (text == " " && (inlines.Count == 0 || inlines[^1] is LineBreak)) return;
            inlines.Add(Styled(style.Href is { } href ? new LinkRun(text, href) : new Run(text), style));
            return;
        }
        switch (node.Tag)
        {
            case "br": inlines.Add(new LineBreak()); return;
            case "img":
                var alt = node.Attributes.GetValueOrDefault("alt", "");
                inlines.Add(Styled(new Run($"[{(alt.Length > 0 ? alt : "image")}]"), style with { Italic = true }));
                return;
            case "script" or "style" or "button" or "svg": return;
        }
        var inner = node.Tag switch
        {
            "strong" or "b" => style with { Bold = true },
            "em" or "i" => style with { Italic = true },
            "code" or "kbd" or "samp" => style with { Code = true },
            "a" => style with { Link = true, Href = WebUrl(node.Attributes.GetValueOrDefault("href")) ?? style.Href },
            "del" or "s" => style with { Strike = true },
            _ => style,
        };
        foreach (var child in node.Children)
            if (child.Tag == "img") inlines.Add(new InlineUIContainer(Picture(child)));
            else if (!child.IsText && child.IsBlock)
            {
                // Block content inside an inline (rare): keep its text on a new line.
                inlines.Add(new LineBreak());
                foreach (var grandChild in child.Children) AddInlines(grandChild, inlines, inner);
            }
            else AddInlines(child, inlines, inner);
    }

    private Inline Styled(Run run, InlineStyle style)
    {
        if (style.Bold) run.FontWeight = FontWeight.SemiBold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Code)
        {
            run.FontFamily = IsCodex ? CodexMono : Monospace;
            run.Background = IsCodex ? CodexInlineBackground : InlineCodeBackground;
            run.FontSize = 13;
        }
        if (style.Link)
        {
            run.Foreground = AccentBrush;
            run.TextDecorations = TextDecorations.Underline;
        }
        if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
        return run;
    }

    private static void TrimInlines(List<Inline> inlines)
    {
        while (inlines.Count > 0 && inlines[0] is Run { Text: " " or "" } or LineBreak) inlines.RemoveAt(0);
        while (inlines.Count > 0 && inlines[^1] is Run { Text: " " or "" } or LineBreak) inlines.RemoveAt(inlines.Count - 1);
        if (inlines.Count > 0 && inlines[0] is Run first) first.Text = first.Text?.TrimStart();
        if (inlines.Count > 0 && inlines[^1] is Run last) last.Text = last.Text?.TrimEnd();
    }

    private static SelectableTextBlock Paragraph(List<Inline> inlines)
    {
        var block = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        block.Inlines ??= [];
        block.Inlines.AddRange(inlines);
        if (inlines.Any(i => i is LinkRun))
        {
            // A SelectableTextBlock takes the pointer for selecting, so links are found by hit
            // testing: a click that selected nothing, on a link's text, opens it.
            block.PointerMoved += (_, e) => block.Cursor = LinkAt(block, e.GetPosition(block)) is null ? null : HandCursor;
            block.PointerExited += (_, _) => block.Cursor = null;
            block.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left || block.SelectionStart != block.SelectionEnd) return;
                if (LinkAt(block, e.GetPosition(block)) is not { } link) return;
                block.FindAncestorOfType<ReplyView>()?.RaiseEvent(new LinkClickedEventArgs(LinkClickedEvent, link.Url));
                e.Handled = true;
            }, RoutingStrategies.Bubble, handledEventsToo: true);
        }
        return block;
    }

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private static LinkRun? LinkAt(SelectableTextBlock block, Point point)
    {
        if (block.Inlines is not { } inlines) return null;
        var hit = block.TextLayout.HitTestPoint(point - new Point(block.Padding.Left, block.Padding.Top));
        if (!hit.IsInside) return null;
        var index = hit.CharacterHit.FirstCharacterIndex;
        // Character positions in the layout: a run counts its text, a line break a new line,
        // and an embedded picture one place.
        var start = 0;
        foreach (var inline in inlines)
        {
            var length = inline switch
            {
                Run run => run.Text?.Length ?? 0,
                LineBreak => Environment.NewLine.Length,
                _ => 1,
            };
            if (index >= start && index < start + length) return inline as LinkRun;
            start += length;
        }
        return null;
    }

    private static void AppendText(Node node, StringBuilder text)
    {
        if (node.IsText) { text.Append(node.Text); return; }
        if (node.Tag == "br") { text.Append('\n'); return; }
        if (node.Tag is "button" or "svg") return;
        foreach (var child in node.Children) AppendText(child, text);
        if (node.Tag is "div" or "p" or "li" or "tr" && text.Length > 0 && text[^1] != '\n') text.Append('\n');
    }
}

public sealed class LinkClickedEventArgs(RoutedEvent routedEvent, string url) : RoutedEventArgs(routedEvent)
{
    public string Url { get; } = url;
}
