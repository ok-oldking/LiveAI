using System.Text.Json;
using LiveAI.Core.Diagnostics;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

public sealed partial class ChatBrowser
{
    private readonly PromptHistory _promptHistory;
    private (string Text, string Name, long Deadline)? _pendingPromptRecord;
    private static readonly string HistoryScript = PageScripts.Get("chat.history_script")
        .Replace("__READ_CONTENT__", PageScripts.ResponseContent.Trim(), StringComparison.Ordinal);

    public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;

    public void RequestRecentChats(string sessionId) => Enqueue(async () =>
    {
        var page = FindPage(sessionId);
        if (page is null)
        {
            RecentChatsLoaded?.Invoke(sessionId, [], "Could not load recent chats");
            return;
        }
        try
        {
            var chats = await ListRecentChatsAsync(page, ProviderFor(page));
            RecentChatsLoaded?.Invoke(sessionId, chats, "");
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            Log.Warning($"Could not list recent chats: {FirstLine(error.Message)}");
            RecentChatsLoaded?.Invoke(sessionId, [], "Could not load recent chats");
        }
    });

    internal async Task<IReadOnlyList<RecentChat>> ListRecentChatsAsync(IPage page, IChatProvider provider)
    {
        await RememberNewChatAsync(page);
        var script = PageScripts.Get("chat.recent_script");
        var links = await page.EvaluateAsync<JsonElement>(script, provider.Id);
        if (!links.Items().Any())
        {
            // Some responsive layouts only mount conversation links while the sidebar is open.
            var open = page.Locator("button[data-testid='open-sidebar-button'], button[aria-label='Open sidebar'], " +
                "button[aria-label='Main menu'], button[aria-label='打开侧边栏'], button[aria-label='展开菜单'], " +
                "button:has(mat-icon[fonticon='side_nav_expand'])");
            var opened = await Dom.ClickIfReadyAsync(open);
            try
            {
                for (var i = 0; i < 10 && !links.Items().Any(); i++)
                {
                    await Task.Delay(150, _stop.Token);
                    links = await page.EvaluateAsync<JsonElement>(script, provider.Id);
                }
            }
            finally
            {
                if (opened) await Dom.ClickIfReadyAsync(page.Locator("button[data-testid='close-sidebar-button'], " +
                    "button[aria-label='Close sidebar'], button[aria-label='关闭侧边栏'], button[aria-label='收起菜单'], " +
                    "button:has(mat-icon[fonticon='side_nav'])"));
            }
        }
        var current = ChatProviders.ConversationKey(provider.Id, page.Url);
        var seen = new HashSet<string>();
        var chats = new List<RecentChat>();
        foreach (var item in links.Items())
        {
            var url = item.Str("url");
            var key = ChatProviders.ConversationKey(provider.Id, url);
            if (key is null || !seen.Add(key)) continue;
            chats.Add(new RecentChat(item.Str("title"), url, _promptHistory.Names(key), key == current));
        }
        return chats;
    }

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(async () =>
    {
        if (FindPage(sessionId) is { } page)
            await OpenRecentChatAsync(page, ProviderFor(page), chat.Target);
    });

    internal async Task OpenRecentChatAsync(IPage page, IChatProvider provider, string url)
    {
        var key = ChatProviders.ConversationKey(provider.Id, url);
        if (key is null) throw new ArgumentException("Expected a conversation on the current site.", nameof(url));
        var options = _options;
        ResetChat(page);
        SetStatus("Loading conversation…");
        try
        {
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            await SyncFocusEmulationAsync();
            var history = await WaitForHistoryAsync(page, provider, key);
            if (await provider.IsLoggedInAsync(page) != true)
                throw new InvalidOperationException("Sign-in required");
            await FinishOpeningAsync(page, provider, options, key, history);
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException)
        {
            Log.Warning($"Could not open recent chat: {FirstLine(error.Message)}");
            OpeningFailed?.Invoke("Could not load this conversation. No prompt was sent.");
        }
    }

    // Pages hydrate in stages. An empty or still changing thread is not evidence that a prompt is absent.
    private async Task<IReadOnlyList<ChatMessage>> WaitForHistoryAsync(IPage page, IChatProvider provider, string key)
    {
        var deadline = Environment.TickCount64 + 15_000;
        var stableSince = Environment.TickCount64;
        IReadOnlyList<ChatMessage> previous = [];
        while (Environment.TickCount64 < deadline)
        {
            if (ChatProviders.ConversationKey(provider.Id, page.Url) != key)
                throw new InvalidOperationException("The conversation changed while loading");
            var messages = await ReadHistoryAsync(page, provider.Id, full: false);
            if (!messages.SequenceEqual(previous) || await provider.IsGeneratingAsync(page))
                stableSince = Environment.TickCount64;
            else if (messages.Any(m => m.IsUser) && Environment.TickCount64 - stableSince >= 1_200)
            {
                var history = await ReadHistoryAsync(page, provider.Id, full: true);
                if (history.Where(m => m.IsUser).SequenceEqual(messages.Where(m => m.IsUser))) return history;
            }
            previous = messages;
            await Task.Delay(300, _stop.Token);
        }
        throw new TimeoutException("Conversation history did not finish loading");
    }

    private static async Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(IPage page, string site, bool full)
    {
        var messages = await page.EvaluateAsync<JsonElement>(HistoryScript, new { site, full });
        return messages.Items().Select(m => new ChatMessage(m.Str("role"), m.Str("text"), m.Str("html"))).ToList();
    }

    private async Task RememberNewChatAsync(IPage page)
    {
        if (_pendingPromptRecord is not { } prompt || _session is not { } session) return;
        if (Environment.TickCount64 > prompt.Deadline)
        {
            _pendingPromptRecord = null;
            return;
        }
        var key = ChatProviders.ConversationKey(session.ProviderId, page.Url);
        if (key is null) return;
        // Don't attribute the prompt to a different conversation opened in the browser.
        var messages = await ReadHistoryAsync(page, session.ProviderId, full: false);
        if (!PromptHistory.Matches(messages, prompt.Text)) return;
        _promptHistory.Remember(key, prompt.Text, prompt.Name);
        _pendingPromptRecord = null;
    }

    private IReadOnlyList<ChatMessage> VisibleHistory(string key, IReadOnlyList<ChatMessage> history)
    {
        // Keep setup exchanges silent and out of the overlay just as in a fresh chat.
        var visible = new List<ChatMessage>();
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (message.IsUser && _promptHistory.Contains(key, message.Text))
            {
                if (i + 1 < history.Count && !history[i + 1].IsUser) i++;
            }
            else visible.Add(message);
        }
        return visible;
    }
}
