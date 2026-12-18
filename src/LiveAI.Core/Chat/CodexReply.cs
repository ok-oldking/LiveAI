using LiveAI.Core.Diagnostics;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LiveAI.Core.Chat;

/// <summary>Renders a Codex reply's Markdown for the overlay and for speech.</summary>
internal sealed class CodexReply(Action<string, bool>? voice)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables(new() { UseGfmRules = true })
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    private string _markdown = "";
    private string _publishedMarkdown = "";
    private string _published = "";

    public ChatMessage Update(string markdown, bool streaming)
    {
        var reply = Format(new ChatMessage("assistant", markdown));
        if (voice == null) return reply;

        // A single newline can still be inside emphasis, a link, or a table before
        // its separator arrives. Only commit closed paragraphs or complete messages.
        _markdown = markdown.ReplaceLineEndings("\n");
        var end = streaming ? _markdown.LastIndexOf("\n\n", StringComparison.Ordinal) : _markdown.Length;
        if (end > 0) Publish(end, final: false);
        return reply;
    }

    public void Finish() => Publish(_markdown.Length, final: true);

    private void Publish(int end, bool final)
    {
        if (voice == null) return;
        var speech = _published;
        if (!_markdown.AsSpan(0, end).SequenceEqual(_publishedMarkdown))
        {
            try
            {
                var markdown = _markdown[..end];
                var document = Parse(markdown);
                foreach (var block in document.Descendants<Block>().Where(b => b is Table or CodeBlock).ToList())
                    block.Parent!.Remove(block);
                speech = PlainText(document);
                _publishedMarkdown = markdown;
            }
            catch (Exception error)
            {
                Log.Warning($"Cannot prepare a Codex reply for speech ({error.GetType().Name}).");
            }
        }
        if (final || speech != _published) voice(speech, final);
        _published = speech;
    }

    public static ChatMessage Format(ChatMessage message)
    {
        if (message.IsUser || message.Html.Length > 0 || message.Text.Length == 0) return message;
        try
        {
            var document = Parse(message.Text);
            var text = PlainText(document);
            if (text.Length == 0) return message;
            return message with { Text = text, Html = document.ToHtml(Pipeline) };
        }
        catch (Exception error)
        {
            Log.Warning($"Cannot format a Codex reply ({error.GetType().Name}).");
            return message;
        }
    }

    private static MarkdownDocument Parse(string markdown)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        // ReplyView loads image sources automatically. Display Markdown images as
        // links instead, leaving network access to an explicit click.
        foreach (var link in document.Descendants<LinkInline>())
        {
            if (link.IsImage && link.FirstChild == null) link.AppendChild(new LiteralInline(link.Url ?? ""));
            link.IsImage = false;
            if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                link.Url = "";
        }
        return document;
    }

    private static string PlainText(MarkdownDocument document)
    {
        using var writer = new StringWriter();
        var plain = new HtmlRenderer(writer)
        {
            EnableHtmlForBlock = false, EnableHtmlForInline = false, EnableHtmlEscape = false
        };
        Pipeline.Setup(plain);
        plain.Render(document);
        return writer.ToString().TrimEnd();
    }
}
