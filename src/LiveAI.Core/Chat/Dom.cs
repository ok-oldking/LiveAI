using System.Text.Json;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

/// <summary>Page helpers shared by chat providers.</summary>
public static class Dom
{
    private const string ClickIfReadyScript = """
        button => {
            if (!button.isConnected || !button.getClientRects().length
                || getComputedStyle(button).visibility !== 'visible'
                || button.matches(':disabled')
                || button.closest('[inert], [aria-disabled="true"]')) return false;
            button.click();
            return true;
        }
        """;

    public static async Task<bool> IsVisibleAsync(ILocator locator)
    {
        try { return await locator.IsVisibleAsync(); }
        catch (PlaywrightException) { return false; }
    }

    public static async Task<int> CountAsync(ILocator locator)
    {
        try { return await locator.CountAsync(); }
        catch (PlaywrightException) { return 0; }
    }

    /// <summary>Click a visible, enabled button in the page; return whether it was clicked.</summary>
    public static async Task<bool> ClickIfReadyAsync(ILocator button)
    {
        try
        {
            if (await button.CountAsync() == 0) return false;
            return await button.First.EvaluateAsync<bool>(ClickIfReadyScript, null, new() { Timeout = 5_000 });
        }
        catch (PlaywrightException) { return false; }
    }

    /// <summary>
    /// Click a button as soon as it is usable, without moving browser focus. A background tab
    /// or an animated composer may never give the stable frames Locator.ClickAsync waits for.
    /// </summary>
    public static async Task ClickWhenReadyAsync(IPage page, ILocator button, int timeoutMs = 15_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) throw new InvalidOperationException("The send button did not become ready");
            bool clicked;
            try { clicked = await button.EvaluateAsync<bool>(ClickIfReadyScript, null, new() { Timeout = remaining }); }
            catch (PlaywrightTimeoutException) { continue; }
            if (clicked) return;
            await page.WaitForTimeoutAsync(Math.Min(100, remaining));
        }
    }

    /// <summary>Display text, display HTML and speech text (without code) of a rendered reply.</summary>
    public static async Task<(string Text, string Html, string Speech)> ReadReplyContentAsync(ILocator element)
    {
        var content = await element.EvaluateAsync<JsonElement>(PageScripts.ResponseContent);
        if (content.ValueKind == JsonValueKind.Object)
        {
            var text = content.Str("text").Trim();
            var speech = content.TryGetProperty("speech", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()!.Trim() : text;
            return (text, content.Str("html"), speech);
        }
        if (content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString()!.Trim();
            return (text, "", text);
        }
        var inner = (await element.InnerTextAsync(new() { Timeout = 1_000 })).Trim();
        return (inner, "", inner);
    }

    public static async Task<IReadOnlyList<ReplyLink>> ReadLinksAsync(ILocator scope)
    {
        var anchors = await scope.Locator("a[href]").EvaluateAllAsync<JsonElement>(
            "elements => elements.map(a => [a.innerText, a.href])");
        var links = new List<ReplyLink>();
        if (anchors.ValueKind != JsonValueKind.Array) return links;
        foreach (var pair in anchors.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2) continue;
            var label = pair[0].ValueKind == JsonValueKind.String ? pair[0].GetString() ?? "" : "";
            var url = pair[1].ValueKind == JsonValueKind.String ? pair[1].GetString() ?? "" : "";
            if (label.Length > 0 && (url.StartsWith("https://") || url.StartsWith("http://")))
                links.Add(new ReplyLink(label, url));
        }
        return links;
    }

    public static string Labels(string element, params string[] labels) =>
        string.Join(", ", labels.Select(label => $"{element}[aria-label=\"{label}\"]"));

    public static async Task<bool> ElapsedOrCancelledAsync(IPage page, int milliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await page.WaitForTimeoutAsync(milliseconds);
        ct.ThrowIfCancellationRequested();
        return true;
    }
}

public static class JsonElementExtensions
{
    public static string Str(this JsonElement element, string name, string fallback = "") =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? fallback,
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => fallback,
            }
            : fallback;

    public static bool Bool(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
            JsonValueKind.Number => value.GetDouble() != 0,
            _ => false,
        };

    public static double? Num(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble())
            ? value.GetDouble() : null;

    public static JsonElement Prop(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    public static IEnumerable<JsonElement> Items(this JsonElement element, string? name = null)
    {
        var array = name is null ? element : element.Prop(name);
        return array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];
    }
}
