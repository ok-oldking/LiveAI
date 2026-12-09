using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace LiveAI.App.Controls;

/// <summary>
/// Renders the reply as native controls. The page script already reduces the site's HTML to
/// a small, safe subset (paragraphs, headings, lists, code, quotes, tables, links), so a
/// tolerant tag reader is enough; anything else is shown as its text.
/// </summary>
public sealed partial class ReplyView : StackPanel
{
    public static readonly StyledProperty<string?> HtmlProperty = AvaloniaProperty.Register<ReplyView, string?>(nameof(Html));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ReplyView, string?>(nameof(Text));

    private static readonly FontFamily Monospace = new("Cascadia Mono, Consolas, monospace");
    private static readonly IBrush CodeBackground = new SolidColorBrush(Color.Parse("#B3050A1C"));
    private static readonly IBrush InlineCodeBackground = new SolidColorBrush(Color.Parse("#33466CB4"));
    private static readonly IBrush RuleBrush = new SolidColorBrush(Color.Parse("#335A78B4"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#4CC9F0"));
    private static readonly IBrush QuoteBrush = new SolidColorBrush(Color.Parse("#93A3C8"));
    private static readonly HashSet<string> VoidTags = ["br", "hr", "img", "input", "meta", "link", "source", "wbr"];
    private static readonly HashSet<string> BlockTags =
        ["p", "div", "section", "article", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "pre", "blockquote",
         "table", "thead", "tbody", "tfoot", "tr", "hr", "figure", "figcaption", "details", "summary", "dl", "dt", "dd"];

    private string _rendered = "";

    public ReplyView()
    {
        Spacing = 8;
    }

    public string? Html { get => GetValue(HtmlProperty); set => SetValue(HtmlProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HtmlProperty || change.Property == TextProperty) Render();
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

    private static void RenderBlocks(IEnumerable<Node> nodes, Avalonia.Controls.Controls target)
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

    private static Control? RenderBlock(Node node)
    {
        switch (node.Tag)
        {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
            {
                var size = node.Tag switch { "h1" => 21.0, "h2" => 19.0, "h3" => 17.0, _ => 15.5 };
                var heading = Paragraph(CollectInlines(node.Children, InlineStyle.Normal with { Bold = true }));
                heading.FontSize = size;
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

    private static Control CodeBlock(Node node)
    {
        var text = new StringBuilder();
        AppendText(node, text);
        var language = node.Attributes.GetValueOrDefault("data-language", "");
        var code = new SelectableTextBlock
        {
            Text = text.ToString().TrimEnd('\n'),
            FontFamily = Monospace,
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
        };
        var content = new StackPanel { Spacing = 4 };
        if (language.Length > 0)
            content.Children.Add(new TextBlock { Text = language, FontSize = 11, Foreground = QuoteBrush });
        content.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = code,
        });
        return new Border { Background = CodeBackground, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10), Child = content };
    }

    private static Control List(Node node)
    {
        var ordered = node.Tag == "ol";
        var number = int.TryParse(node.Attributes.GetValueOrDefault("start"), out var start) ? start : 1;
        var panel = new StackPanel { Spacing = 4 };
        foreach (var item in node.Children)
        {
            if (item.IsText && string.IsNullOrWhiteSpace(item.Text)) continue;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*") };
            var marker = new TextBlock
            {
                Text = ordered ? $"{number++}." : "•",
                Foreground = AccentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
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

    private static Control Table(Node node)
    {
        var rows = new List<Node>();
        void FindRows(Node parent)
        {
            foreach (var child in parent.Children)
                if (child.Tag == "tr") rows.Add(child);
                else if (child.Tag is "thead" or "tbody" or "tfoot") FindRows(child);
        }
        FindRows(node);
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Children.Count(c => c.Tag is "td" or "th"));
        var grid = new Grid();
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var column = 0;
            foreach (var cell in rows[r].Children.Where(c => c.Tag is "td" or "th"))
            {
                var header = cell.Tag == "th";
                var text = Paragraph(CollectInlines(cell.Children, InlineStyle.Normal with { Bold = header }));
                var border = new Border
                {
                    BorderBrush = RuleBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 5, 18, 5),
                    Child = text,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, column++);
                grid.Children.Add(border);
            }
        }
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = grid,
        };
    }

    // ------------------------------------------------------------------
    // Inlines

    private sealed record InlineStyle(bool Bold, bool Italic, bool Code, bool Link, bool Strike)
    {
        public static InlineStyle Normal { get; } = new(false, false, false, false, false);
    }

    private static List<Inline> CollectInlines(IEnumerable<Node> nodes, InlineStyle style)
    {
        var inlines = new List<Inline>();
        foreach (var node in nodes) AddInlines(node, inlines, style);
        TrimInlines(inlines);
        return inlines;
    }

    private static void AddInlines(Node node, List<Inline> inlines, InlineStyle style)
    {
        if (node.IsText)
        {
            var text = Whitespace().Replace(node.Text!, " ");
            if (text.Length == 0) return;
            if (text == " " && (inlines.Count == 0 || inlines[^1] is LineBreak)) return;
            inlines.Add(Styled(new Run(text), style));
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
            "a" => style with { Link = true },
            "del" or "s" => style with { Strike = true },
            _ => style,
        };
        foreach (var child in node.Children)
            if (!child.IsText && child.IsBlock)
            {
                // Block content inside an inline (rare): keep its text on a new line.
                inlines.Add(new LineBreak());
                foreach (var grandChild in child.Children) AddInlines(grandChild, inlines, inner);
            }
            else AddInlines(child, inlines, inner);
    }

    private static Inline Styled(Run run, InlineStyle style)
    {
        if (style.Bold) run.FontWeight = FontWeight.SemiBold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Code)
        {
            run.FontFamily = Monospace;
            run.Background = InlineCodeBackground;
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
        return block;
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
