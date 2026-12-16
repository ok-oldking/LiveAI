using System.Net;
using System.Text;
using LiveAI.Core.Diagnostics;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LiveAI.Core.Chat;

internal static class DesktopReply
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables(new() { UseGfmRules = true })
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    // Window text is already rendered. Keep the same paragraph boundaries for
    // speech and the overlay, including spaces surrounding a styled run.
    public static ChatMessage FromWindow(IReadOnlyList<DesktopControl> content)
    {
        var text = new StringBuilder();
        var html = new StringBuilder();
        string block = "";
        void StartBlock(string next, string language = "")
        {
            if (block != "") html.Append($"</{block}>");
            if (block != next)
            {
                if (block == "li") html.Append("</ul>");
                if (block == "tr") html.Append("</table>");
                if (next == "li") html.Append("<ul>");
                if (next == "tr") html.Append("<table>");
            }
            block = next;
            if (next == "") return;
            if (text.Length > 0) text.Append('\n');
            html.Append(language.Length == 0 ? $"<{next}>" : $"<pre data-language=\"{WebUtility.HtmlEncode(language)}\">");
        }

        bool item = false, row = false, styled = false;
        for (int i = 0; i < content.Count; i++)
        {
            var node = content[i];
            if (node.Role is "changes-card" or "resource-card")
            {
                StartBlock("");
                var kind = node.Role == "changes-card" ? "changes" : "resource";
                html.Append($"<div data-codex-card=\"{kind}\">");
                while (i + 1 < content.Count && content[i + 1].Role == "description")
                    html.Append($"<span>{WebUtility.HtmlEncode(content[++i].Name)}</span>");
                html.Append("</div>");
                styled = true;
                continue;
            }
            // The language is a separate label before the Copy code control.
            // A single line can consist of many syntax-colored text ranges.
            var label = node.Role == "description" && !node.Style.Code && !node.Style.Inline &&
                node.Name.Length <= 32 && node.Name.All(c => char.IsLetterOrDigit(c) || "#+.-_".Contains(c)) &&
                i + 1 < content.Count && content[i + 1].Role == "code-start";
            if (label || node.Role == "code-start")
            {
                if (label) i++;
                if (i + 1 >= content.Count || !content[i + 1].Style.Code) continue;
                StartBlock("pre", label ? node.Name.Trim() : "");
                while (i + 1 < content.Count && content[i + 1].Style.Code)
                {
                    var run = content[++i];
                    if (!run.Style.Inline && text.Length > 0 && text[^1] != '\n' && !run.Name.StartsWith('\n'))
                    {
                        text.Append('\n');
                        html.Append('\n');
                    }
                    text.Append(run.Name);
                    var source = WebUtility.HtmlEncode(run.Name);
                    html.Append(run.Style.CodeColor is int color
                        ? $"<span data-color=\"#{color:X6}\">{source}</span>" : source);
                }
                styled = true;
                continue;
            }
            if (node.Role == "listitem")
            {
                item = true;
                if (node.Name.Length == 0 || (i + 1 < content.Count && content[i + 1].Role == "description"
                    && node.Name == content[i + 1].Name)) continue;
            }
            if (node.Role == "row") { row = true; continue; }
            var value = WebUtility.HtmlEncode(node.Name);
            if (node.Role is "columnheader" or "gridcell" or "cell")
            {
                if (row || block != "tr") StartBlock("tr");
                else text.Append('\t');
                row = false;
                var cell = node.Role == "columnheader" ? "th" : "td";
                html.Append($"<{cell}>{value}</{cell}>");
                text.Append(node.Name);
                styled = true;
                continue;
            }

            var style = node.Style;
            var tag = node.Role == "heading" ? "h3" : item ? "li" :
                style.Code && node.Name.Contains('\n') ? "pre" : "p";
            if (!style.Inline || tag != "p" || block is not ("p" or "li")) StartBlock(tag);
            item = false;
            styled |= tag != "p" || style != default || node.Role == "mention";
            if (style.Code || node.Role == "mention") value = $"<code>{value}</code>";
            if (style.Italic) value = $"<em>{value}</em>";
            if (style.Bold) value = $"<strong>{value}</strong>";
            html.Append(value);
            text.Append(node.Name);
        }
        StartBlock("");
        return new ChatMessage("assistant", text.ToString().Trim(), styled ? html.ToString() : "");
    }

    public static ChatMessage Format(ChatMessage message)
    {
        if (message.IsUser || message.Html.Length > 0 || message.Text.Length == 0) return message;
        try
        {
            var document = Markdown.Parse(message.Text, Pipeline);
            // ReplyView loads image sources automatically. Display Markdown images as
            // links instead, leaving network access to an explicit click.
            foreach (var link in document.Descendants<LinkInline>())
            {
                if (link.IsImage && link.FirstChild == null) link.AppendChild(new LiteralInline(link.Url ?? ""));
                link.IsImage = false;
                if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    link.Url = "";
            }

            // Use the same parse for the overlay and for plain subtitles/local speech.
            using var writer = new StringWriter();
            var plain = new HtmlRenderer(writer)
            {
                EnableHtmlForBlock = false, EnableHtmlForInline = false, EnableHtmlEscape = false
            };
            Pipeline.Setup(plain);
            plain.Render(document);
            var text = writer.ToString().TrimEnd();
            if (text.Length == 0) return message;
            return message with { Text = text, Html = document.ToHtml(Pipeline) };
        }
        catch (Exception error)
        {
            Log.Warning($"Cannot format desktop reply ({error.GetType().Name}).");
            return message;
        }
    }
}
