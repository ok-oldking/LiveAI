using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using Microsoft.Playwright;

namespace LiveAI.Tests;

public class PromptTests
{
    [Theory]
    [InlineData("en", "dictate", "Charts, images", "listening alone")]
    [InlineData("zh", "语音输入", "图表、图片", "只听语音")]
    public void ExistingProfilesGetGeneralVoiceGuidanceOnlyInTheDefault(string language, string dictation,
        string visuals, string listening)
    {
        var settings = new AppSettings();
        var prompts = settings.Prompts[language];
        prompts.Items[0] = prompts.Selected with { Text = "Previous default" };
        prompts.Add("My copy", "Previous default");
        var custom = prompts.Selected;

        settings.Normalize();

        Assert.Contains(dictation, prompts.Items[0].Text);
        Assert.Contains(visuals, prompts.Items[0].Text);
        Assert.Contains(listening, prompts.Items[0].Text);
        Assert.DoesNotMatch(@"(?i)\b(?:games?|gaming)\b|游戏", prompts.Items[0].Text);
        Assert.Equal(custom, prompts.Selected);
    }

    [Fact]
    public void EachLanguageStartsWithOnlyTheProtectedDefaultAndAllowsCustomPrompts()
    {
        var settings = new AppSettings();
        Assert.NotEqual(settings.Prompts["en"].Selected.Text, settings.Prompts["zh"].Selected.Text);
        foreach (var prompts in settings.Prompts.Values)
        {
            var original = Assert.Single(prompts.Items);
            Assert.True(original.IsDefault);
            prompts.EditSelected("Changed", "Changed");
            prompts.DeleteSelected();
            Assert.Equal(original, prompts.Selected);
            prompts.Add("My prompt", original.Text);
            prompts.EditSelected("Guide", "Start here");
            Assert.Equal("Guide", prompts.Selected.Name);
            Assert.Equal("Start here", prompts.Selected.Text);
        }
    }

    [Fact]
    public void MigrationRemovesOnlyUneditedSamplesAndFallsBackToDefault()
    {
        var settings = new AppSettings();
        var en = settings.Prompts["en"];
        var zh = settings.Prompts["zh"];
        var hints = new ChatPrompt("hints", "Spoiler-free hints", "Be my game guide. Give one hint at a time based on my screenshots and questions. Avoid plot spoilers and puzzle solutions unless I ask for them. For now, just say “Ready”.");
        var translate = new ChatPrompt("translate", "屏幕翻译", "请把游戏截图中的对话、菜单和任务目标翻译成简体中文。优先翻译我问到的部分，看不清的地方请说明。现在只需回复“准备好了”。");
        en.Items.AddRange([hints, hints with { Id = "copy" }]);
        zh.Items.Add(translate);
        en.SelectedId = hints.Id;
        zh.SelectedId = translate.Id;
        settings.Normalize();
        Assert.True(en.Selected.IsDefault);
        Assert.True(zh.Selected.IsDefault);
        Assert.Equal(["default", "copy"], en.Items.Select(p => p.Id));
        Assert.Single(zh.Items);

        en.Items.Add(hints with { Name = "Personal" });
        zh.Items.Add(translate with { Text = "自己的指令" });
        en.SelectedId = hints.Id;
        zh.SelectedId = translate.Id;
        settings.Normalize();
        Assert.Equal("Personal", en.Selected.Name);
        Assert.Equal("自己的指令", zh.Selected.Text);
    }

    [Fact]
    public void PromptsRoundTripIndependentlyAndOldDestinationsAreDiscarded()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """
                {"default_provider":"gemini","chat_destination":"https://chatgpt.com/c/old","chat_window":"old"}
                """);
            var store = new SettingsStore(path);
            var en = store.Settings.Prompts["en"];
            en.Add("Remove me", "Temporary");
            var deleted = en.SelectedId;
            en.DeleteSelected();
            en.Add("Guide", "First line\nSecond line");
            var zh = store.Settings.Prompts["zh"];
            zh.Add("自定义", "请用中文回答。");
            store.SaveNow();
            var loaded = new SettingsStore(path).Settings;
            Assert.Equal("gemini", loaded.DefaultProvider);
            Assert.DoesNotContain("chat_destination", File.ReadAllText(path));
            Assert.DoesNotContain("chat_window", File.ReadAllText(path));
            Assert.Equal(en.Selected, loaded.Prompts["en"].Selected);
            Assert.DoesNotContain(loaded.Prompts["en"].Items, p => p.Id == deleted);
            Assert.Equal(zh.Selected, loaded.Prompts["zh"].Selected);
            Assert.DoesNotContain(loaded.Prompts["zh"].Items, p => p.Id == en.SelectedId);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void InvalidSelectionAndChangedDefaultRecoverWithoutLosingCustomPrompts()
    {
        var settings = new AppSettings();
        var en = settings.Prompts["en"];
        var original = en.Selected;
        en.Items = [null!, original with { Text = "override" }, new("custom", "Mine", "Keep me"), new("empty", "Empty", " ")];
        en.SelectedId = "empty";
        settings.Prompts.Remove("zh");
        settings.Normalize();
        Assert.Equal(original, en.Selected);
        Assert.Equal(2, en.Items.Count);
        Assert.Equal("Keep me", en.Items[1].Text);
        Assert.True(settings.Prompts["zh"].Selected.IsDefault);
    }

    [Theory]
    [InlineData("en", "None")]
    [InlineData("zh", "无")]
    public void NoneRemainsAnOffSwitchOutsideTheSavedPromptList(string language, string label)
    {
        var settings = new AppSettings();
        var prompts = settings.Prompts[language];
        prompts.Items.Add(new ChatPrompt("none", label, ""));
        settings.Normalize();
        Assert.Equal([ChatPrompt.DefaultId, ChatPrompt.NoneId], prompts.Choices.Select(p => p.Id));
        prompts.SelectedId = ChatPrompt.NoneId;
        prompts.EditSelected("Edited", "Not empty");
        prompts.DeleteSelected();
        settings.Normalize();
        Assert.Equal(label, prompts.Selected.Name);
        Assert.Equal("", prompts.Selected.Text);
        Assert.True(prompts.Selected.IsReadOnly);
        Assert.True(Assert.Single(prompts.Items).IsDefault);
    }

    private static string BrowserChannel()
    {
        var chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google/Chrome/Application/chrome.exe");
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft/Edge/Application/msedge.exe");
        Skip.IfNot(File.Exists(chrome) || File.Exists(edge), "Requires Chrome or Edge");
        return File.Exists(chrome) ? "chrome" : "msedge";
    }

    private static Task<IBrowser> LaunchAsync(IPlaywright playwright) =>
        playwright.Chromium.LaunchAsync(new() { Channel = BrowserChannel(), Headless = true });

    // Exercise the actual provider composers without contacting the sites or using a signed-in profile.
    [SkippableTheory]
    [InlineData("chatgpt", "https://chatgpt.com/c/old")]
    [InlineData("gemini", "https://gemini.google.com/app/old")]
    public async Task OpensFreshPageAndSendsOnePromptBeforeExposingSession(string site, string oldChat)
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        var signedIn = false;
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = signedIn ? new { user = true } : new { } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <a href="https://accounts.google.com/signin">Sign in</a>
                <form>
                  <div class="ql-editor" contenteditable="true" role="textbox" id="prompt-textarea"></div>
                  <button data-testid="send-button" aria-label="Send message" type="button">Send</button>
                </form>
                <script>
                  document.querySelector('button').onclick = () => {
                    const message = document.createElement('user-query');
                    message.dataset.messageAuthorRole = 'user';
                    message.textContent = document.querySelector('div').innerText;
                    document.body.append(message);
                  };
                </script>
                """ }));
        await page.GotoAsync(oldChat);
        var options = new BrowserOptions(false, site, [], "Opening message", new Dictionary<string, ModelChoice>());
        var historyPath = Path.Combine(Path.GetTempPath(), $"liveai-prompts-{Guid.NewGuid():N}.json");
        await using var chat = new ChatBrowser(options, promptHistoryPath: historyPath);
        var provider = chat.Providers[site];
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        await chat.BeginChatAsync(page, provider);
        Assert.Equal(provider.HomeUrl, page.Url);
        await chat.TrySendOpeningPromptAsync();
        Assert.Null(session);
        Assert.Equal(0, await page.Locator("user-query").CountAsync());
        signedIn = true;
        await page.Locator("a").EvaluateAsync("a => a.remove()");
        await page.EvaluateAsync("url => history.replaceState(null, '', url)", oldChat);
        await chat.TrySendOpeningPromptAsync();
        Assert.Equal(provider.HomeUrl, page.Url);
        Assert.Null(session);
        await page.Locator("a").EvaluateAsync("a => a.remove()");
        await chat.TrySendOpeningPromptAsync();
        await chat.TrySendOpeningPromptAsync();
        Assert.Equal(site, session?.ProviderId);
        Assert.Equal(["Opening message"], await page.Locator("user-query").AllTextContentsAsync());
        Assert.False(await provider.IsNewChatReadyAsync(page));

        var first = session;
        chat.Reconfigure(options with { OpeningPrompt = "新的提示词" });
        await chat.BeginChatAsync(page, provider);
        Assert.Null(session);
        await page.Locator("a").EvaluateAsync("a => a.remove()");
        await chat.TrySendOpeningPromptAsync();
        Assert.NotNull(session);
        Assert.NotEqual(first, session);
        Assert.Equal(["新的提示词"], await page.Locator("user-query").AllTextContentsAsync());

        // Some providers only assign a conversation URL after the send has completed.
        try
        {
            await page.EvaluateAsync("url => history.replaceState(null, '', url)", oldChat);
            await chat.TrySendOpeningPromptAsync();
            var saved = new PromptHistory(historyPath);
            Assert.True(saved.Contains(site + "/old", "新的提示词"));
            Assert.False(saved.Contains(site + "/old", "Opening message"));
        }
        finally { File.Delete(historyPath); }

        chat.Reconfigure(options with { OpeningPrompt = "", OpeningPromptName = "None" });
        await chat.BeginChatAsync(page, provider);
        await page.Locator("a").EvaluateAsync("a => a.remove()");
        await chat.TrySendOpeningPromptAsync();
        Assert.NotNull(session);
        Assert.Equal(0, await page.Locator("user-query").CountAsync());
        await page.EvaluateAsync("url => history.replaceState(null, '', url)", oldChat);
        await chat.TrySendOpeningPromptAsync();
        Assert.False(File.Exists(historyPath));
    }

    [Theory]
    [InlineData("chatgpt", "https://chatgpt.com/c/abc?model=test", "chatgpt/abc")]
    [InlineData("gemini", "https://gemini.google.com/u/1/app/abc/#end", "gemini/abc")]
    [InlineData("chatgpt", "https://chatgpt.com/g/g-p-42-example/c/abc", "chatgpt/abc")]
    [InlineData("chatgpt", "https://chatgpt.com/g/demo/c/abc", null)]
    [InlineData("chatgpt", "https://chatgpt.com/g/demo/project", null)]
    [InlineData("gemini", "https://chatgpt.com/c/abc", null)]
    [InlineData("gemini", "https://gemini.google.com/app", null)]
    public void OnlyDirectChatsHaveKeys(string site, string url, string? expected) =>
        Assert.Equal(expected, ChatProviders.ConversationKey(site, url));

    [Fact]
    public void OnlyWholeUserMessagesCountAsEvidence()
    {
        ChatMessage[] history = [new("assistant", "Test"), new("user", "Can you explain Test?"), new("user", "My\n  prompt")];
        Assert.False(PromptHistory.Matches(history, "Test"));
        Assert.True(PromptHistory.Matches(history, "My prompt"));
        Assert.False(PromptHistory.Matches(history, "My prompt!"));
    }

    [SkippableTheory]
    [InlineData("chatgpt", "https://chatgpt.com/c/example")]
    [InlineData("gemini", "https://gemini.google.com/app/example")]
    public async Task RecentChatChecksHistoryAndSavedPromptsAcrossRestarts(string site, string url)
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        var folder = Directory.CreateTempSubdirectory("liveai-recent-");
        var path = Path.Combine(folder.FullName, "chat-prompts.json");
        var previous = "First prompt";
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = $$"""
                <nav><conversations-list>
                  <a href="{{url}}">My chat</a><a href="{{url}}?duplicate">Same chat</a>
                  <a href="/g/demo/project">Project</a><a href="https://example.com/c/other">Other site</a>
                </conversations-list></nav>
                <user-query data-message-author-role="user">{{previous}}</user-query>
                <model-response data-message-author-role="assistant"><div class="markdown">Ready</div></model-response>
                <user-query data-message-author-role="user">My question</user-query>
                <model-response data-message-author-role="assistant"><div class="markdown">My answer</div></model-response>
                <form>
                  <div class="ql-editor" contenteditable="true" role="textbox" id="prompt-textarea"></div>
                  <button data-testid="send-button" aria-label="Send message" type="button">Send</button>
                </form>
                <script>
                  document.querySelector('button').onclick = () => {
                    const message = document.createElement('user-query');
                    message.dataset.messageAuthorRole = 'user';
                    message.textContent = document.querySelector('#prompt-textarea').innerText;
                    message.id = 'sent';
                    document.body.append(message);
                  };
                </script>
                """ }));
        try
        {
            var first = new BrowserOptions(false, site, [], previous, new Dictionary<string, ModelChoice>(), OpeningPromptName: "Guide");
            async Task<ChatSession> Open(BrowserOptions options)
            {
                await using var chat = new ChatBrowser(options, promptHistoryPath: path);
                var provider = chat.Providers[site];
                ChatSession? session = null;
                chat.SessionChanged += value => session = value;
                chat.OpeningFailed += message => Assert.Fail(message);
                await chat.OpenRecentChatAsync(page, provider, url);
                var recent = Assert.Single(await chat.ListRecentChatsAsync(page, provider));
                Assert.Equal("My chat", recent.Title);
                Assert.True(recent.IsCurrent);
                if (options.OpeningPrompt == "") Assert.DoesNotContain(options.OpeningPromptName, recent.PromptNames);
                else Assert.Contains(options.OpeningPromptName, recent.PromptNames);
                return Assert.IsType<ChatSession>(session);
            }

            await Open(first with { OpeningPrompt = "", OpeningPromptName = "None" });
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            var loaded = await Open(first);
            Assert.Equal(["My question", "My answer"], loaded.History!.Select(m => m.Text));
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            previous = "Older messages no longer rendered";
            await Open(first with { OpeningPromptName = "Renamed" });
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            await Open(first with { OpeningPrompt = "Edited instructions" });
            Assert.Equal(["Edited instructions"], await page.Locator("#sent").AllTextContentsAsync());
            await Open(first);
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            Assert.DoesNotContain("Edited instructions", File.ReadAllText(path));

            // A redirect to another chat must never receive the selected prompt.
            await page.RouteAsync(url, route => route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = "<script>history.replaceState(null, '', location.pathname + '-other')</script>",
            }));
            await using var redirected = new ChatBrowser(first, promptHistoryPath: path);
            string? failure = null;
            redirected.OpeningFailed += message => failure = message;
            await redirected.OpenRecentChatAsync(page, redirected.Providers[site], url);
            Assert.Equal(url + "-other", page.Url);
            Assert.Contains("No prompt was sent", failure);
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
        }
        finally { folder.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ChatGptProjectDestinationAndConversationLinksStayScoped()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <nav><a href="/g/g-p-123-demo/project">Demo</a>
                  <a href="/g/g-p-123-demo/c/chat">Project chat</a>
                  <a href="/c/outside">Outside</a>
                  <a href="https://example.com/g/g-p-123-demo/c/wrong">External</a>
                </nav><form><div role="textbox" contenteditable="true" id="prompt-textarea"></div></form>
                """ }));
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "", new Dictionary<string, ModelChoice>()));
        var provider = chat.Providers["chatgpt"];
        await page.GotoAsync(provider.HomeUrl);
        var chats = await chat.ListRecentChatsAsync(page, provider);
        Assert.Equal(2, chats.Count);
        var project = Assert.IsType<ChatProject>(chats[0].Scope);
        Assert.Equal("Demo", project.Name);
        Assert.Null(chats[1].Scope);
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        await chat.BeginChatAsync(page, provider, project);
        await chat.TrySendOpeningPromptAsync();
        Assert.Equal(project.Id, page.Url);
        Assert.Equal(project, session?.Project);
    }

    [SkippableFact]
    public async Task SwitchingWebProjectsResumesTheFirstScopedConversationWithoutSending()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        var project = new ChatProject("https://chatgpt.com/g/g-p-demo/project", "Demo", "ChatGPT");
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <nav>
                  <a href="/c/outside">Outside</a>
                  <a href="/g/g-p-demo/project">Demo</a>
                  <a href="/g/g-p-demo/c/latest">Latest</a>
                  <a href="/g/g-p-demo/c/older">Older</a>
                </nav>
                <div data-message-author-role="user">Question</div>
                <div data-message-author-role="assistant"><div class="markdown">Answer</div></div>
                <form><div id="prompt-textarea" role="textbox" contenteditable="true"></div></form>
                """ }));
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "Do not send", new Dictionary<string, ModelChoice>()));
        var provider = chat.Providers["chatgpt"];
        await page.GotoAsync(provider.HomeUrl);
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        chat.OpeningFailed += error => Assert.Fail(error);
        await chat.SwitchProjectAsync(page, provider, project);
        Assert.Equal("https://chatgpt.com/g/g-p-demo/c/latest", page.Url);
        Assert.Equal("Latest", session?.Title);
        Assert.Equal(project, session?.Project);
        Assert.Equal(["Question", "Answer"], session!.History!.Select(m => m.Text));
        Assert.Empty(await page.Locator("#prompt-textarea").InnerTextAsync());

        var previous = session.Id;
        await page.RouteAsync(provider.HomeUrl, route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = """<form><div id="prompt-textarea" role="textbox" contenteditable="true"></div></form>"""
        }));
        await chat.SwitchProjectAsync(page, provider, null);
        Assert.Null(session);
        await chat.TrySendOpeningPromptAsync();
        Assert.NotNull(session);
        Assert.NotEqual(previous, session.Id);
        Assert.Null(session.Project);
        Assert.Null(session.History);
        Assert.Equal(provider.HomeUrl, page.Url);
        Assert.Empty(await page.Locator("#prompt-textarea").InnerTextAsync());
    }

    [SkippableFact]
    public async Task CollapsedWebProjectLoadsWithoutChangingTheActiveChat()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var context = await playwright.Chromium.LaunchPersistentContextAsync("",
            new() { Channel = BrowserChannel(), Headless = true });
        var page = context.Pages.Single();
        var project = new ChatProject("https://chatgpt.com/g/g-p-123-demo/project", "Demo", "ChatGPT");
        await context.RouteAsync("**/*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html", Body = route.Request.Url == project.Id
                ? """<main><a href="/c/inside">Inside</a></main><nav><a href="/c/unrelated">Other</a></nav>"""
                : """<nav><a href="/g/g-p-123-demo/project">Demo</a><a href="/c/current">Current</a></nav>"""
        }));
        await page.GotoAsync("https://chatgpt.com/c/current");
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "", new Dictionary<string, ModelChoice>()));
        var item = Assert.Single(await chat.ListRecentChatsAsync(page, chat.Providers["chatgpt"], project));
        Assert.Equal("Inside", item.Title);
        Assert.Equal(project, item.Scope);
        Assert.Equal("https://chatgpt.com/c/current", page.Url);
        Assert.Same(page, Assert.Single(context.Pages));
    }
}
