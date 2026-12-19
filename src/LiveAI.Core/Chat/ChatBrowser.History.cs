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

    public event Action<string, IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    public event Action<string, string>? ConversationTitleChanged;
    private ChatProject? _openingProject;

    public void RequestProjects(string sessionId) => Enqueue(async () =>
    {
        if (FindPage(sessionId) is not { } page) return;
        try
        {
            var provider = ProviderFor(page);
            var projects = provider.Id == "chatgpt" ? Projects(await SidebarAsync(page, provider)) : [];
            ProjectsLoaded?.Invoke(sessionId, projects, "");
        }
        catch (PlaywrightException) { ProjectsLoaded?.Invoke(sessionId, [], "Could not load projects"); }
    });

    public void OpenProjectChat(string sessionId, ChatProject project) => Enqueue(async () =>
    {
        if (FindPage(sessionId) is not { } page || ProviderFor(page).Id != "chatgpt" ||
            !ChatProviders.IsProjectUrl(project.Id)) return;
        await BeginChatAsync(page, ProviderFor(page), project);
    });

    public void SwitchProject(string sessionId, ChatProject? project) => Enqueue(async () =>
    {
        if (FindPage(sessionId) is { } page) await SwitchProjectAsync(page, ProviderFor(page), project);
        else OpeningFailed?.Invoke("The chat tab was closed");
    });

    internal async Task SwitchProjectAsync(IPage page, IChatProvider provider, ChatProject? project)
    {
        if (project == null)
        {
            await BeginChatAsync(page, provider, sendPrompt: false);
            return;
        }
        if (provider.Id != "chatgpt" || !ChatProviders.IsProjectUrl(project.Id))
        {
            OpeningFailed?.Invoke("This chat site cannot open projects");
            return;
        }
        try
        {
            var chats = await ListRecentChatsAsync(page, provider, project);
            if (chats.FirstOrDefault() is { } latest)
                await OpenRecentChatAsync(page, provider, latest.Target, latest.Title, project, sendPrompt: false);
            else
                await BeginChatAsync(page, provider, project, sendPrompt: false);
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            Log.Warning($"Could not list project chats: {FirstLine(error.Message)}");
            OpeningFailed?.Invoke("Could not load recent chats");
        }
    }

    private static List<ChatProject> Projects(JsonElement links) => links.Items()
        .Where(l => l.Bool("isProject") && ChatProviders.IsProjectUrl(l.Str("url")))
        .Select(l => new ChatProject(l.Str("url"), l.Str("title"), "ChatGPT")).ToList();

    public void RequestRecentChats(string sessionId, ChatProject? project = null) => Enqueue(async () =>
    {
        var page = FindPage(sessionId);
        if (page is null)
        {
            RecentChatsLoaded?.Invoke(sessionId, [], "Could not load recent chats");
            return;
        }
        try
        {
            var chats = await ListRecentChatsAsync(page, ProviderFor(page), project);
            RecentChatsLoaded?.Invoke(sessionId, chats, "");
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            Log.Warning($"Could not list recent chats: {FirstLine(error.Message)}");
            RecentChatsLoaded?.Invoke(sessionId, [], "Could not load recent chats");
        }
    });

    internal async Task<IReadOnlyList<RecentChat>> ListRecentChatsAsync(IPage page, IChatProvider provider, ChatProject? project = null)
    {
        await RememberNewChatAsync(page);
        var links = await SidebarAsync(page, provider);
        if (project != null && provider.Id == "chatgpt" && ChatProviders.IsProjectUrl(project.Id)
            && !links.Items().Any(l => !l.Bool("isProject") && l.Str("scope") == project.Id)
            && new Uri(page.Url).GetLeftPart(UriPartial.Path).TrimEnd('/') != project.Id)
            links = await ProjectLinksAsync(page, project);
        var projects = Projects(links);
        if (project != null) projects.Add(project);
        var current = ChatProviders.ConversationKey(provider.Id, page.Url);
        var seen = new HashSet<string>();
        var chats = new List<RecentChat>();
        foreach (var item in links.Items())
        {
            if (project != null && item.Str("scope") != project.Id) continue;
            var url = item.Str("url");
            var key = ChatProviders.ConversationKey(provider.Id, url);
            if (key is null || !seen.Add(key)) continue;
            var scope = projects.FirstOrDefault(p => p.Id == item.Str("scope"));
            chats.Add(new RecentChat(item.Str("title"), url, _promptHistory.Names(key), key == current,
                scope?.Name, Scope: scope));
        }
        return chats;
    }

    // Collapsed projects may expose just a landing link. Use a temporary background
    // target in LiveAI's persistent Chromium profile to preserve the active conversation.
    private async Task<JsonElement> ProjectLinksAsync(IPage page, ChatProject project)
    {
        var session = await page.Context.NewCDPSessionAsync(page);
        string? target = null;
        try
        {
            var marker = $"about:blank#liveai-{Guid.NewGuid():N}";
            var created = await session.SendAsync("Target.createTarget",
                new Dictionary<string, object> { ["url"] = marker, ["background"] = true });
            target = created?.GetProperty("targetId").GetString();
            IPage? tab = null;
            for (int i = 0; i < 30 && tab == null; i++)
            {
                tab = page.Context.Pages.FirstOrDefault(p => p.Url == marker);
                if (tab == null) await Task.Delay(75, _stop.Token);
            }
            if (tab == null) throw new TimeoutException("Project page did not open");
            await tab.GotoAsync(project.Id, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 12_000 });
            var script = PageScripts.Get("chat.recent_script");
            for (int i = 0; ; i++)
            {
                if (new Uri(tab.Url).GetLeftPart(UriPartial.Path).TrimEnd('/') != project.Id)
                    throw new PlaywrightException("Project page changed");
                var links = await tab.EvaluateAsync<JsonElement>(script, "chatgpt");
                if (i >= 20 || links.Items().Any(l => !l.Bool("isProject") && l.Str("scope") == project.Id))
                    return links;
                await Task.Delay(200, _stop.Token);
            }
        }
        finally
        {
            try
            {
                if (target != null) await session.SendAsync("Target.closeTarget",
                    new Dictionary<string, object> { ["targetId"] = target });
            }
            finally { await session.DetachAsync(); }
        }
    }

    private async Task<JsonElement> SidebarAsync(IPage page, IChatProvider provider)
    {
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
        return links;
    }

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(async () =>
    {
        if (FindPage(sessionId) is { } page)
            await OpenRecentChatAsync(page, ProviderFor(page), chat.Target, chat.Title, chat.Scope);
    });

    internal async Task OpenRecentChatAsync(IPage page, IChatProvider provider, string url, string? title = null,
        ChatProject? project = null, bool sendPrompt = true)
    {
        var key = ChatProviders.ConversationKey(provider.Id, url);
        if (key is null) throw new ArgumentException("Expected a conversation on the current site.", nameof(url));
        var options = sendPrompt ? _options : _options with { OpeningPrompt = "" };
        ResetChat(page);
        SetStatus("Loading conversation…");
        try
        {
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            await SyncFocusEmulationAsync();
            var history = await WaitForHistoryAsync(page, provider, key);
            if (await provider.IsLoggedInAsync(page) != true)
                throw new InvalidOperationException("Sign-in required");
            await FinishOpeningAsync(page, provider, options, key, history, title, project);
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
}
