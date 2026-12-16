using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Controls;

public sealed partial class ReplyView
{
    private static readonly IBrush CodexRule = Brush.Parse("#393A3C");
    private static readonly IBrush CodexInlineBackground = Brush.Parse("#303031");
    private static readonly FontFamily CodexMono = new("Consolas, Cascadia Mono, monospace");

    private static Border Frame(Control content) => new()
    {
        BorderBrush = CodexRule, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 8, 14, 12), Child = content
    };

    private static Control? CodexCard(Node node, string kind)
    {
        var values = node.Children.Where(c => c.Tag == "span").Select(TextOf).ToArray();
        if (values.Length == 0) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var value in values)
        {
            var color = kind == "changes" && value.StartsWith('+') ? "#73D49F"
                : kind == "changes" && value.StartsWith('-') ? "#FF8585"
                : row.Children.Count == 0 ? "#F5F5F5" : "#ABACAF";
            row.Children.Add(new TextBlock { Text = value, FontSize = 13, Foreground = Brush.Parse(color) });
        }
        return Frame(row);
    }

    private static Control CodexCode(Node node, string language, string source)
    {
        var code = new SelectableTextBlock
        {
            FontFamily = CodexMono, FontSize = 12, LineHeight = 19, TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        // Keep the clipboard payload independent of wrapping and syntax highlighting.
        if (node.Children.Any(c => c.Attributes.ContainsKey("data-color")))
        {
            code.Inlines = [];
            foreach (var part in node.Children)
            {
                var run = new Run(part.Text ?? string.Concat(part.Children.Select(c => c.Text)));
                if (part.Attributes.TryGetValue("data-color", out var color) && Color.TryParse(color, out var rgb))
                    run.Foreground = new SolidColorBrush(rgb);
                code.Inlines.Add(run);
            }
        }
        else code.Text = source;
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = code
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        header.Children.Add(new TextBlock
        {
            Text = "</>", FontFamily = CodexMono, FontSize = 13, VerticalAlignment = VerticalAlignment.Center
        });
        var label = new TextBlock
        {
            Text = language is "cs" or "csharp" ? "C#" : language, FontSize = 13, FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 1);
        header.Children.Add(label);
        var wrap = new ToggleButton
        {
            Classes = { "icon" }, Width = 28, Height = 28,
            Content = new PathIcon { Width = 15, Height = 15, Data = Geometry.Parse(
                "M2 4H22V6H2Z M2 9H17A5 5 0 0 1 17 19H14V22L9 18L14 14V17H17A3 3 0 0 0 17 11H2Z M2 15H7V17H2Z") }
        };
        AutomationProperties.SetName(wrap, T("Wrap code"));
        ToolTip.SetTip(wrap, T("Wrap code"));
        wrap.IsCheckedChanged += (_, _) =>
        {
            var enabled = wrap.IsChecked == true;
            code.TextWrapping = enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
            scroller.HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        };
        Grid.SetColumn(wrap, 2);
        header.Children.Add(wrap);
        var copy = CopyButton(source);
        copy.Margin = default;
        copy.Width = copy.Height = 28;
        copy.Foreground = wrap.Foreground = Brushes.White;
        Grid.SetColumn(copy, 3);
        header.Children.Add(copy);
        return Frame(new StackPanel { Spacing = 4, Children = { header, scroller } });
    }
}
