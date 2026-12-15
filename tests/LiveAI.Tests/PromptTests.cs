using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using Microsoft.Playwright;

namespace LiveAI.Tests;

public class PromptTests
{
    [Theory]
    [InlineData("en", "dictate", "Charts, images", "listening alone")]
    [InlineData("zh", "语音输入", "图表、图片", "只听语音")]
    public void ExistingProfilesGetVoiceGuidanceOnlyInTheDefault(string language, string dictation, string visuals, string listening)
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
        Assert.Equal(custom, prompts.Selected);
    }

    [Fact]
    public void EachLanguageHasOneProtectedDefaultAndEditablePresets()
    {
        var settings = new AppSettings();
        Assert.NotEqual(settings.Prompts["en"].Selected.Text, settings.Prompts["zh"].Selected.Text);
        foreach (var prompts in settings.Prompts.Values)
        {
            var original = Assert.Single(prompts.Items, p => p.IsDefault);
            Assert.True(prompts.Items.Count >= 3);
            prompts.EditSelected("Changed", "Changed");
            prompts.DeleteSelected();
            Assert.Equal(original, prompts.Selected);
            prompts.SelectedId = prompts.Items[1].Id;
            prompts.EditSelected("Guide", "Start here");
            Assert.Equal("Guide", prompts.Selected.Name);
            Assert.Equal("Start here", prompts.Selected.Text);
        }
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
            en.SelectedId = "translate";
            en.DeleteSelected();
            en.Add("Guide", "First line\nSecond line");
            store.Settings.Prompts["zh"].SelectedId = "hints";
            store.SaveNow();
            var loaded = new SettingsStore(path).Settings;
            Assert.Equal("gemini", loaded.DefaultProvider);
            Assert.DoesNotContain("chat_destination", File.ReadAllText(path));
            Assert.DoesNotContain("chat_window", File.ReadAllText(path));
            Assert.Equal(en.Selected, loaded.Prompts["en"].Selected);
            Assert.DoesNotContain(loaded.Prompts["en"].Items, p => p.Id == "translate");
            Assert.Equal("hints", loaded.Prompts["zh"].SelectedId);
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

    private static async Task<IBrowser> LaunchAsync(IPlaywright playwright)
    {
        var chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google/Chrome/Application/chrome.exe");
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft/Edge/Application/msedge.exe");
        Skip.IfNot(File.Exists(chrome) || File.Exists(edge), "Requires Chrome or Edge");
        return await playwright.Chromium.LaunchAsync(new()
        {
            Channel = File.Exists(chrome) ? "chrome" : "msedge", Headless = true,
        });
    }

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
    }

    [Theory]
    [InlineData("chatgpt", "https://chatgpt.com/c/abc?model=test", "chatgpt/abc")]
    [InlineData("gemini", "https://gemini.google.com/u/1/app/abc/#end", "gemini/abc")]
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
                Assert.Contains(options.OpeningPromptName, recent.PromptNames);
                return Assert.IsType<ChatSession>(session);
            }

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
}
