using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public sealed class CodexReplyTests
{
    [Fact]
    public void SkipsQuotedTablesButKeepsPipesInProse()
    {
        var speech = new List<string>();
        var reply = new CodexReply((text, _) => speech.Add(text));
        var display = reply.Update("""
            Use a | b.

            > | Key | Value |
            > | --- | --- |
            > | Hidden | 42 |

            Finished.
            """, streaming: false);
        reply.Finish();
        Assert.Contains("<table>", display.Html);
        Assert.Contains("Hidden", display.Text);
        Assert.NotEmpty(speech);
        Assert.All(speech, text =>
        {
            Assert.Contains("Use a | b.", text);
            Assert.DoesNotContain("Hidden", text);
            Assert.EndsWith("Finished.", text);
        });
    }

    [Fact]
    public void RendersBlocksAndUnfinishedFences()
    {
        var reply = CodexReply.Format(new ChatMessage("assistant", """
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
        var reply = CodexReply.Format(new ChatMessage("assistant", """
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
}
