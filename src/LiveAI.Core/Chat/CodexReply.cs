using LiveAI.Core.Diagnostics;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LiveAI.Core.Chat;

/// <summary>Renders a Codex reply's Markdown for the overlay and for speech.</summary>
internal static class CodexReply
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables(new() { UseGfmRules = true })
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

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
            Log.Warning($"Cannot format a Codex reply ({error.GetType().Name}).");
            return message;
        }
    }
}
