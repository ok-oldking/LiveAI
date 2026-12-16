using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public sealed class DesktopReplyTests
{
    [Fact]
    public void DesktopSampleKeepsNamedListItemsAndOneCopyableCSharpBlock()
    {
        var page = DesktopChatPage.Parse([
            new("main", "main", ""),
            new("a", "heading", "ChatGPT said:"),
            new("list", "list", ""),
            new("one", "listitem", "Apple"),
            new("two", "listitem", "Pear"),
            new("row", "row", ""),
            new("cell", "gridcell", "Count"),
            new("value", "gridcell", "3"),
            new("table", "button", "Copy table"),
            new("lang", "description", "C#"),
            new("wrap", "button", "Enable word wrap"),
            new("copy-code", "button", "Copy code"),
            new("keyword", "description", "var ", Style: new(Code: true, CodeColor: 0xF8A6C8)),
            new("name", "description", "count ", Style: new(Inline: true, Code: true)),
            new("op", "description", "= ", Style: new(Inline: true, Code: true)),
            new("number", "description", "3", Style: new(Inline: true, Code: true, CodeColor: 0xF1A275)),
            new("end", "description", ";", Style: new(Inline: true, Code: true)),
            new("copy", "button", "Copy"),
            new("editor", "composer", "Ask ChatGPT")
        ])!;
        Assert.True(page.ReplyComplete);
        var reply = Assert.Single(page.Messages);
        Assert.Equal("Apple\nPear\nCount\t3\nvar count = 3;", reply.Text);
        Assert.StartsWith("<ul><li>Apple</li><li>Pear</li></ul>", reply.Html);
        Assert.EndsWith("<pre data-language=\"C#\"><span data-color=\"#F8A6C8\">var </span>count = " +
            "<span data-color=\"#F1A275\">3</span>;</pre>", reply.Html);
    }

    [Fact]
    public void CodeRunsKeepIndentationAndCardsStayOutOfSpeech()
    {
        var reply = DesktopReply.FromWindow([
            new("lead", "description", "Example:"),
            new("copy", "code-start", "复制代码"),
            new("line", "description", "if (x < y)", Style: new(Code: true)),
            new("indent", "description", "    ", Style: new(Code: true)),
            new("next", "description", "Go();", Style: new(Code: true, Inline: true)),
            new("files", "changes-card", "View changed files"),
            new("count", "description", "Edited 2 files"),
            new("add", "description", "+8"),
            new("remove", "description", "-3")
        ]);
        Assert.Equal("Example:\nif (x < y)\n    Go();", reply.Text);
        Assert.Contains("<pre>if (x &lt; y)\n    Go();</pre>", reply.Html);
        Assert.Contains("data-codex-card=\"changes\"", reply.Html);
    }

    [Fact]
    public void RendersBlocksAndUnfinishedFences()
    {
        var reply = DesktopReply.Format(new ChatMessage("assistant", """
            > **Tip** — 你好

            1. [Docs](https://example.org/docs)
            2. *Next*

            | Key | Value |
            | --- | --- |
            | Count | 2 |

            ```cs
            if (n < 3)
                n++;
            """));
        Assert.Contains("<blockquote>", reply.Html);
        Assert.Contains("<ol>", reply.Html);
        Assert.Contains("<a href=\"https://example.org/docs\">Docs</a>", reply.Html);
        Assert.Contains("<table>", reply.Html);
        Assert.Contains("<td>Count</td>", reply.Html);
        Assert.Contains("<pre><code class=\"language-cs\">if (n &lt; 3)\n    n++;", reply.Html);
        Assert.Contains("</code></pre>", reply.Html);
        Assert.Contains("Tip — 你好", reply.Text);
        Assert.Contains("if (n < 3)\n    n++;", reply.Text);
        Assert.DoesNotContain("https://", reply.Text);
    }

    [Fact]
    public void EscapesRawHtmlAndNeverEmbedsMarkdownImages()
    {
        var reply = DesktopReply.Format(new ChatMessage("assistant", """
            <img src="https://example.org/raw"> <script>hello</script>

            ![Photo](https://example.org/image) [local](file:///example.txt)
            """));
        Assert.Contains("&lt;img", reply.Html);
        Assert.DoesNotContain("<img", reply.Html);
        Assert.DoesNotContain("<script>", reply.Html);
        Assert.DoesNotContain("file:", reply.Html);
        Assert.Contains("<a href=\"https://example.org/image\">Photo</a>", reply.Html);
        Assert.Contains("local", reply.Text);
    }

    [Fact]
    public void RestoresStyledRunsAndTablesInAnExistingWindowConversation()
    {
        var page = DesktopChatPage.Parse([
            new("main", "main", ""),
            new("q", "heading", "You said:"),
            new("question", "description", "Test"),
            new("a", "heading", "ChatGPT said:"),
            new("intro", "description", "Use "),
            new("bold", "description", "bold", Style: new(Inline: true, Bold: true)),
            new("and", "description", " and ", Style: new(Inline: true)),
            new("italic", "description", "italics", Style: new(Inline: true, Italic: true)),
            new("dot", "description", ".", Style: new(Inline: true)),
            new("next", "description", "Then "),
            new("code", "description", "x < y", Style: new(Inline: true, Code: true)),
            new("r1", "row", ""),
            new("h1", "columnheader", "Key"),
            new("h2", "columnheader", "Value"),
            new("r2", "row", ""),
            new("c1", "gridcell", "A & B"),
            new("c2", "gridcell", "2"),
            new("table-action", "button", "Copy table"),
            new("end", "description", "Done"),
            new("copy", "button", "Copy"),
            new("editor", "composer", "Work with Codex")
        ])!;
        var reply = DesktopReply.Format(page.Messages[1]);
        Assert.Equal("Use bold and italics.\nThen x < y\nKey\tValue\nA & B\t2\nDone", reply.Text);
        Assert.Equal("<p>Use <strong>bold</strong> and <em>italics</em>.</p>" +
            "<p>Then <code>x &lt; y</code></p>" +
            "<table><tr><th>Key</th><th>Value</th></tr><tr><td>A &amp; B</td><td>2</td></tr></table>" +
            "<p>Done</p>", reply.Html);
    }

    [Fact]
    public void KeepsWindowHeadingsAndListItemsWithoutChangingMessageIdentity()
    {
        var page = DesktopChatPage.Parse([
            new("main", "main", ""),
            new("q", "heading", "You said:"),
            new("question", "description", "**Literal**"),
            new("a", "heading", "Codex said:"),
            new("heading", "heading", "Examples"),
            new("first", "listitem", ""),
            new("one", "description", "<tag>"),
            new("second", "listitem", ""),
            new("two", "description", "Two"),
            new("end", "description", "Done"),
            new("copy", "button", "Copy"),
            new("edit", "composer", "Work with Codex")
        ])!;
        Assert.True(page.ReplyComplete);
        Assert.Equal(new ChatMessage("user", "**Literal**"), DesktopReply.Format(page.Messages[0]));
        var reply = DesktopReply.Format(page.Messages[1]);
        Assert.Equal("Examples\n<tag>\nTwo\nDone", reply.Text);
        Assert.Equal("<h3>Examples</h3><ul><li>&lt;tag&gt;</li><li>Two</li></ul><p>Done</p>", reply.Html);
    }
}
