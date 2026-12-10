using System.Text.Json;
using System.Text.RegularExpressions;
using LiveAI.Core.Diagnostics;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

/// <summary>
/// Drives gemini.google.com: prompts, screenshots, skills (shown as projects) and chats.
/// Read aloud is not automated, so replies use local voice when it is set up.
/// </summary>
public sealed partial class GeminiProvider : IChatProvider
{
    public string Id => "gemini";
    public string DisplayName => "Gemini";
    public string HomeUrl => "https://gemini.google.com/app";
    public Capability Capabilities => Capability.Headless | Capability.ImageUpload | Capability.Dictation;

    private static readonly HashSet<string> AuthHosts = ["accounts.google.com", "myaccount.google.com"];
    private const int RecentChatLimit = 5;
    private const string SkillUrlPrefix = "https://gemini.google.com/skill/";
    private const int PromptAcceptTimeoutMs = 10_000;
    private const int DictationResultTimeoutMs = 20_000;
    private const int DictationPollMs = 200;

    private const string ComposerCss =
        "rich-textarea div.ql-editor[contenteditable=\"true\"][role=\"textbox\"], div.ql-editor[contenteditable=\"true\"][role=\"textbox\"]";
    private const string ComposerSelector =
        "rich-textarea div.ql-editor[contenteditable=\"true\"][role=\"textbox\"]:visible, div.ql-editor[contenteditable=\"true\"][role=\"textbox\"]:visible";
    private const string InlineChipSelector = "span.inline-chip, [data-at-mention-chip=\"true\"]";
    private const string AtMentionsPanelSelector = "#at-mentions-v2-panel, .at-mentions-v2-panel[role=\"menu\"]";
    private const string ModePickerButtonSelector = "button[data-test-id=\"bard-mode-menu-button\"]:visible";
    private const string ModeMenuSelector =
        "gem-menu[data-test-id=\"gem-mode-menu\"][data-visible=\"true\"], gem-menu[data-test-id=\"gem-mode-menu\"]:not([data-visible=\"false\"])";

    private static readonly ThinkingOption[] DefaultThinkingLevels =
    [
        new("Low", "Low", "Fast and efficient"),
        new("Medium", "Medium", "Balanced depth"),
        new("High", "High", "Extra thorough"),
    ];

    private const string OpenSidebarSelector =
        "button[aria-label=\"Open sidebar\"]:visible, button[aria-label=\"Main menu\"]:visible, " +
        "button[aria-label=\"展开菜单\"]:visible, button[aria-label=\"打开侧边栏\"]:visible, " +
        "button[aria-label=\"展開選單\"]:visible, button[aria-label=\"開啟側邊欄\"]:visible, " +
        "button:has(mat-icon[fonticon=\"side_nav_expand\"]):visible, button:has(mat-icon[data-mat-icon-name=\"side_nav_expand\"]):visible";
    private const string CloseSidebarSelector =
        "button[aria-label=\"Close sidebar\"]:visible, button[aria-label=\"收起菜单\"]:visible, " +
        "button[aria-label=\"关闭侧边栏\"]:visible, button[aria-label=\"收合選單\"]:visible, " +
        "button[aria-label=\"關閉側邊欄\"]:visible, button:has(mat-icon[fonticon=\"side_nav\"]):visible, " +
        "button:has(mat-icon[data-mat-icon-name=\"side_nav\"]):visible";

    private const string AttachmentPreviewSelector = "uploader-file-preview";
    private const string AttachmentRemoveSelector =
        "uploader-file-preview .gem-attachment-close-button button, " +
        "uploader-file-preview button[aria-label*=\"close\" i], uploader-file-preview button[aria-label*=\"remove\" i], " +
        "uploader-file-preview button[aria-label*=\"移除\"], uploader-file-preview button[aria-label*=\"删除\"], " +
        "uploader-file-preview button[aria-label*=\"關閉\"], uploader-file-preview button[aria-label*=\"关闭\"], " +
        "uploader-file-preview button";
    private const string SendButtonSelector =
        "button[aria-label=\"Send message\"]:visible, button[aria-label=\"发送消息\"]:visible, " +
        "button[aria-label=\"傳送訊息\"]:visible, .send-button-container button.send-button:not(.stop):visible, " +
        "button.send-button:not(.stop):visible";

    // One button toggles dictation: "Dictate" when idle, "Stop dictation" while listening.
    private static readonly string[] DictationIdleLabels = ["Dictate", "语音输入", "語音輸入"];
    private static readonly string[] DictationActiveLabels = ["Stop dictation", "停止语音输入", "停止語音輸入"];

    private static readonly string StopButtonSelector = BuildStopSelector();
    private static readonly string DictationButtonSelector = string.Join(", ",
        new[] { "speech-dictation-mic-button button" }
            .Concat(DictationIdleLabels.Concat(DictationActiveLabels).Select(label => $"button[aria-label^=\"{label}\"]")));

    private const string ResponseSelector = "model-response";
    private const string ResponseTextSelector = "message-content .markdown";
    // Rendered only once a reply is complete.
    private const string CompletionControlsSelector =
        "message-actions copy-button, message-actions [data-test-id=\"more-menu-button\"], message-actions [data-test-id=\"thumb-up-button\"]";

    private static string BuildStopSelector()
    {
        // The dictation button also shows a "stop" icon while it listens.
        var notDictation = string.Concat(DictationActiveLabels.Select(label => $":not([aria-label^=\"{label}\"])"));
        var icons = from icon in new[] { "stop", "stop_circle" }
                    from attribute in new[] { "fonticon", "data-mat-icon-name" }
                    select $"button{notDictation}:has(mat-icon[{attribute}=\"{icon}\"]):visible";
        return "button[aria-label=\"Stop response\"]:visible, button[aria-label=\"Stop generating\"]:visible, " +
               "button[aria-label=\"停止回答\"]:visible, button[aria-label=\"停止回應\"]:visible, " +
               "button[aria-label=\"停止生成\"]:visible, button.send-button.stop:visible, " + string.Join(", ", icons);
    }

    private IReadOnlyList<ThinkingOption> _cachedThinkingLevels = [];

    public bool MatchesUrl(string url) => ChatProviders.IdForUrl(url) == Id;

    public async Task<bool?> IsLoggedInAsync(IPage page)
    {
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var uri)) return null;
        if (AuthHosts.Contains(uri.Host)) return false;
        if (!MatchesUrl(page.Url)) return null;
        try
        {
            var result = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.gemini_login_check_script"));
            return result.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        }
        catch (PlaywrightException) { return null; }
    }

    // ------------------------------------------------------------------
    // Prompting

    public async Task<string?> TurnMarkerAsync(IPage page)
    {
        var responses = page.Locator(ResponseSelector);
        return await responses.CountAsync() == 0 ? null : await ResponseIdAsync(responses.Last);
    }

    private static async Task<string?> ResponseIdAsync(ILocator response)
    {
        var content = response.Locator("message-content[id]");
        return await content.CountAsync() == 0 ? null : await content.First.GetAttributeAsync("id");
    }

    public Task<bool> StopGeneratingAsync(IPage page) => Dom.ClickIfReadyAsync(page.Locator(StopButtonSelector));

    public async Task<bool> IsGeneratingAsync(IPage page)
    {
        if (await Dom.IsVisibleAsync(page.Locator(StopButtonSelector).First)) return true;
        try
        {
            var responses = page.Locator(ResponseSelector);
            if (await responses.CountAsync() > 0)
            {
                var markdown = responses.Last.Locator(ResponseTextSelector).Last;
                return await markdown.CountAsync() > 0 && await markdown.GetAttributeAsync("aria-busy") == "true";
            }
        }
        catch (PlaywrightException) { }
        return false;
    }

    public async Task<bool> DismissBlockingPopupAsync(IPage page)
    {
        try
        {
            if (!await page.EvaluateAsync<bool>(PageScripts.Get("gemini.dismiss_popup_script"))) return false;
        }
        catch (PlaywrightException) { return false; }
        Log.Info("Dismissed Gemini break reminder popup");
        try { await page.WaitForTimeoutAsync(150); } catch (PlaywrightException) { }
        return true;
    }

    public async Task SendAsync(IPage page, string text, byte[]? screenshotWebp, bool preserveAttachments, CancellationToken ct)
    {
        await DismissBlockingPopupAsync(page);
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        if (!preserveAttachments) await ClearAttachmentsAsync(page);
        if (screenshotWebp is not null) await UploadScreenshotAsync(page, screenshotWebp, preserveAttachments);
        else if (preserveAttachments && await ScreenshotUploadStateAsync(page) != "missing") await WaitForScreenshotUploadAsync(page);

        if (await composer.Locator(InlineChipSelector).CountAsync() > 0)
        {
            if (await page.EvaluateAsync<bool>(PageScripts.Get("gemini.prepare_chip_composer_script")) && text.Length > 0)
                await page.Keyboard.InsertTextAsync(text);
        }
        else if (text.Length > 0 || (screenshotWebp is null && !preserveAttachments))
        {
            await composer.FillAsync(text);
        }

        await DismissBlockingPopupAsync(page);
        // The send button renders only once the editor has input or an attachment.
        var send = page.Locator(SendButtonSelector).First;
        try { await send.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }); }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            if (!await DismissBlockingPopupAsync(page)) throw;
            await send.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        }
        var before = await page.EvaluateAsync<int>("() => document.querySelectorAll('user-query').length");
        await Dom.ClickWhenReadyAsync(page, send);
        await WaitForPromptAcceptedAsync(page, before);
    }

    private static async Task WaitForPromptAcceptedAsync(IPage page, int userQueriesBefore)
    {
        var script = PageScripts.Get("gemini.prompt_accepted_script");
        var deadline = Environment.TickCount64 + PromptAcceptTimeoutMs;
        while (true)
        {
            if (await page.EvaluateAsync<bool>(script, userQueriesBefore)) return;
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new TimeoutException($"Gemini did not accept the prompt within {PromptAcceptTimeoutMs} ms");
            await Task.Delay((int)Math.Min(100, remaining));
        }
    }

    public Task<string> UsageLimitMessageAsync(IPage page) => Task.FromResult("");

    // ------------------------------------------------------------------
    // Composer

    public async Task<string> ReadComposerTextAsync(IPage page)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        return ((await composer.EvaluateAsync<string?>(PageScripts.Get("gemini.read_composer_text_script"))) ?? "").Trim();
    }

    /// <summary>Replace the prompt text, keeping a selected skill's chip.</summary>
    public async Task SetComposerTextAsync(IPage page, string text)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        if (await composer.Locator(InlineChipSelector).CountAsync() > 0
            && await page.EvaluateAsync<bool>(PageScripts.Get("gemini.prepare_chip_composer_script")))
        {
            if (text.Length > 0) await page.Keyboard.InsertTextAsync(text);
            return;
        }
        await composer.FillAsync(text, new() { Timeout = 5_000 });
    }

    public async Task ClearComposerAsync(IPage page)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        await composer.FillAsync("");
    }

    // ------------------------------------------------------------------
    // Skills ("projects") and recent chats

    public async Task<Destinations> ListDestinationsAsync(IPage page)
    {
        var projects = (await ListSkillsAsync(page)).Select(name => new Destination(name, SkillUrl(name))).ToList();
        return new Destinations(projects, await ListRecentChatsAsync(page));
    }

    private static string SkillUrl(string name) => SkillUrlPrefix + Uri.EscapeDataString(name);

    private static string? SkillNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "gemini.google.com") return null;
        if (!uri.AbsolutePath.StartsWith("/skill/")) return null;
        var name = Uri.UnescapeDataString(uri.AbsolutePath["/skill/".Length..].Trim('/')).Trim();
        return name.Length > 0 ? name : null;
    }

    private async Task<List<string>> ListSkillsAsync(IPage page)
    {
        await DismissBlockingPopupAsync(page);
        if (!await Dom.IsVisibleAsync(page.Locator(ComposerSelector).First)) return [];
        var trigger = await page.EvaluateAsync<string?>(PageScripts.Get("gemini.prepare_at_trigger_script"));
        if (string.IsNullOrEmpty(trigger)) return [];
        try
        {
            await page.Keyboard.TypeAsync(trigger, new() { Delay = 20 });
            await page.Locator(AtMentionsPanelSelector).First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 3_000 });
            var found = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.read_skills_script"));
            return found.Items().Where(i => i.ValueKind == JsonValueKind.String)
                .Select(i => i.GetString()!.Trim()).Where(s => s.Length > 0).ToList();
        }
        catch (PlaywrightException error)
        {
            Log.Debug($"Could not read Gemini skills from the @ menu: {error.Message}");
            return [];
        }
        finally
        {
            try
            {
                await page.Keyboard.PressAsync("Escape");
                await page.WaitForTimeoutAsync(100);
                for (var i = 0; i < trigger.Length; i++) await page.Keyboard.PressAsync("Backspace");
            }
            catch (PlaywrightException) { }
        }
    }

    private async Task<List<Destination>> ListRecentChatsAsync(IPage page)
    {
        var chats = await ReadRecentChatsAsync(page);
        if (chats.Count > 0) return chats;
        var open = page.Locator(OpenSidebarSelector).First;
        if (!await Dom.IsVisibleAsync(open)) return [];
        var opened = false;
        try
        {
            await open.ClickAsync(new() { Timeout = 2_000 });
            opened = true;
            for (var i = 0; i < 10 && chats.Count == 0; i++)
            {
                chats = await ReadRecentChatsAsync(page);
                if (chats.Count == 0) await page.WaitForTimeoutAsync(150);
            }
        }
        catch (PlaywrightException error) { Log.Debug($"Could not expand the Gemini sidebar: {error.Message}"); }
        finally
        {
            if (opened)
            {
                try
                {
                    var close = page.Locator(CloseSidebarSelector).First;
                    if (await Dom.IsVisibleAsync(close)) await close.ClickAsync(new() { Timeout = 2_000 });
                }
                catch (PlaywrightException) { }
            }
        }
        return chats;
    }

    private async Task<List<Destination>> ReadRecentChatsAsync(IPage page)
    {
        var found = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.recent_chats_script"), RecentChatLimit);
        return found.Items()
            .Select(item => (Title: item.Str("title"), Url: item.Str("url")))
            .Where(item => MatchesUrl(item.Url))
            .Select(item => new Destination(item.Title.Length > 0 ? item.Title : item.Url, item.Url))
            .ToList();
    }

    public bool IsConversationUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && MatchesUrl(url)
        && Regex.IsMatch(uri.AbsolutePath, "/app/[0-9a-zA-Z]+", RegexOptions.None);

    /// <summary>Reading Gemini conversations is not supported yet; the view keeps the replies it saw.</summary>
    public Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(IPage page) => Task.FromResult<IReadOnlyList<ChatMessage>>([]);

    public async Task OpenDestinationAsync(IPage page, string url)
    {
        if (!MatchesUrl(url)) throw new ArgumentException($"Not a Gemini address: {url}");
        var skill = SkillNameFromUrl(url);
        if (skill is not null) { await OpenSkillAsync(page, skill); return; }
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
    }

    [GeneratedRegex(@"^(/u/\d+)/")]
    private static partial Regex AccountPrefix();

    [GeneratedRegex(@"^(?:/u/\d+)?/app$")]
    private static partial Regex FreshAppPath();

    private string AppHomeUrl(string currentUrl)
    {
        if (Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "gemini.google.com")
        {
            var match = AccountPrefix().Match(uri.AbsolutePath);
            if (match.Success) return $"https://{uri.Host}{match.Groups[1].Value}/app";
        }
        return HomeUrl;
    }

    private async Task OpenSkillAsync(IPage page, string skillName)
    {
        await DismissBlockingPopupAsync(page);
        var hasTurns = await page.Locator(ResponseSelector).CountAsync() > 0;
        if (Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && (!FreshAppPath().IsMatch(uri.AbsolutePath.TrimEnd('/')) || hasTurns))
        {
            await page.GotoAsync(AppHomeUrl(page.Url), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        }
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10_000 });
        var panel = page.Locator(AtMentionsPanelSelector).First;
        // Right after start the editor may drop the "@" or type it before the menu listens.
        for (var attempt = 0; ; attempt++)
        {
            await composer.FillAsync("");
            await composer.ClickAsync();
            await page.Keyboard.TypeAsync("@", new() { Delay = 20 });
            try
            {
                await panel.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 3_000 });
                break;
            }
            catch (PlaywrightTimeoutException) when (attempt < 3)
            {
                Log.Info("Gemini skills menu did not open; typing @ again");
                await page.Keyboard.PressAsync("Escape");
                await page.WaitForTimeoutAsync(500 * (attempt + 1));
            }
        }
        var mark = PageScripts.Get("gemini.mark_skill_button_script");
        var matched = await page.EvaluateAsync<bool>(mark, skillName);
        if (!matched)
        {
            await page.Keyboard.TypeAsync(skillName, new() { Delay = 20 });
            await page.WaitForTimeoutAsync(250);
            matched = await page.EvaluateAsync<bool>(mark, skillName);
        }
        if (!matched)
        {
            try { await page.Keyboard.PressAsync("Escape"); await composer.FillAsync(""); } catch (PlaywrightException) { }
            throw new InvalidOperationException($"Skill not found: {skillName}");
        }
        await panel.Locator("button[data-live-gpt-skill-target=\"1\"]").First.ClickAsync(new() { Timeout = 5_000 });
        await page.WaitForFunctionAsync("""
            () => {
                const editor = [...document.querySelectorAll('div.ql-editor[role="textbox"]')].find(e => e.getClientRects().length);
                return !!editor && Boolean(editor.querySelector('span.inline-chip, [data-at-mention-chip="true"]'));
            }
            """, null, new() { Timeout = 5_000, PollingInterval = 100 });
    }

    // ------------------------------------------------------------------
    // Model and thinking level

    [GeneratedRegex(@"^(?:gemini\s+)?\d", RegexOptions.IgnoreCase)]
    private static partial Regex VersionLabel();

    private static (string Display, string Description, bool IsAuto) FormatModel(string modeId, string label, string sublabel)
    {
        if (sublabel.Length > 0 && VersionLabel().IsMatch(sublabel))
            return (sublabel.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) ? sublabel : $"Gemini {sublabel}", label, false);
        var display = label.Length > 0 ? label : sublabel.Length > 0 ? sublabel : modeId;
        var isAuto = label.ToLowerInvariant() is "auto" or "自动" or "自動" || modeId == "8c46e95b1a07cecc";
        return (display, label.Length > 0 ? sublabel : "", isAuto);
    }

    private async Task<ILocator?> OpenModeMenuAsync(IPage page)
    {
        await DismissBlockingPopupAsync(page);
        var button = page.Locator(ModePickerButtonSelector).First;
        if (!await Dom.IsVisibleAsync(button)) return null;
        var menu = page.Locator(ModeMenuSelector).First;
        if (await Dom.IsVisibleAsync(menu)) return menu;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt == 2) await button.EvaluateAsync("el => el.click()");
            else await button.ClickAsync(new() { Timeout = 3_000, Force = attempt > 0 });
            try
            {
                await menu.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 2_000 });
                return menu;
            }
            catch (PlaywrightException) when (attempt < 2)
            {
                await page.WaitForTimeoutAsync(300);
            }
        }
        return null;
    }

    private static async Task CloseModeMenuAsync(IPage page)
    {
        try
        {
            var menu = page.Locator(ModeMenuSelector).First;
            if (!await Dom.IsVisibleAsync(menu)) return;
            await page.Keyboard.PressAsync("Escape");
            try { await menu.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 1_000 }); } catch (PlaywrightException) { }
            if (await Dom.IsVisibleAsync(menu))
            {
                var shield = page.Locator("bard-mode-switcher .popover-click-shield").First;
                if (await Dom.IsVisibleAsync(shield)) { await shield.ClickAsync(new() { Timeout = 1_000, Force = true }); await page.WaitForTimeoutAsync(200); }
            }
            if (await Dom.IsVisibleAsync(menu))
            {
                var button = page.Locator(ModePickerButtonSelector).First;
                if (await Dom.IsVisibleAsync(button)) await button.ClickAsync(new() { Timeout = 1_000, Force = true });
            }
            await page.WaitForTimeoutAsync(250);
        }
        catch (PlaywrightException) { }
    }

    public async Task<ModelPickerState> ListModelOptionsAsync(IPage page)
    {
        if (await OpenModeMenuAsync(page) is null) return ModelPickerState.Empty;
        JsonElement raw;
        try { raw = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.read_mode_menu_script")); }
        finally { await CloseModeMenuAsync(page); }
        if (raw.ValueKind != JsonValueKind.Object) return ModelPickerState.Empty;

        var liveThinking = new List<ThinkingOption>();
        string selectedThinkingId = "", selectedThinkingLabel = "";
        foreach (var item in raw.Items("thinking"))
        {
            if (item.Bool("disabled")) continue;
            var label = item.Str("label").Trim();
            if (label.Length == 0) continue;
            var option = new ThinkingOption(label, label, item.Str("sublabel").Trim());
            liveThinking.Add(option);
            if (item.Bool("checked")) { selectedThinkingId = option.Id; selectedThinkingLabel = option.Label; }
        }
        if (liveThinking.Count > 0) _cachedThinkingLevels = liveThinking;
        IReadOnlyList<ThinkingOption> fallback = liveThinking.Count > 0 ? liveThinking
            : _cachedThinkingLevels.Count > 0 ? _cachedThinkingLevels : DefaultThinkingLevels;

        var hasThinking = raw.Bool("hasThinking");
        var models = new List<ModelOption>();
        var selectedModel = "";
        foreach (var item in raw.Items("models"))
        {
            var modeId = item.Str("id").Trim();
            if (modeId.Length == 0 || item.Bool("locked") || item.Bool("disabled")) continue;
            var (display, description, isAuto) = FormatModel(modeId, item.Str("label").Trim(), item.Str("sublabel").Trim());
            IReadOnlyList<ThinkingOption> levels;
            if (item.Bool("checked"))
            {
                selectedModel = modeId;
                levels = hasThinking ? liveThinking : [];
            }
            else levels = isAuto ? [] : fallback;
            models.Add(new ModelOption(modeId, display, description, item.Str("badge").Trim(), levels));
        }
        if (!hasThinking) selectedThinkingId = selectedThinkingLabel = "";
        var header = raw.Str("thinkingHeader").Trim();
        return new ModelPickerState(models, selectedModel, selectedThinkingId, selectedThinkingLabel,
            header.Length > 0 ? header : "Thinking level");
    }

    public async Task<ModelPickerState> SelectModelAsync(IPage page, string modelId, string thinkingId)
    {
        modelId = modelId.Trim();
        thinkingId = thinkingId.Trim();
        var menu = await OpenModeMenuAsync(page) ?? throw new InvalidOperationException("The model picker was not found");
        try
        {
            var raw = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.read_mode_menu_script"));
            var current = raw.Items("models").FirstOrDefault(item => item.Bool("checked")).Str("id").Trim();
            if (modelId.Length > 0 && modelId != current)
            {
                var target = menu.Locator($"gem-menu-item[role=\"menuitemradio\"][data-mode-id=\"{modelId}\"]").First;
                if (await target.CountAsync() == 0) throw new InvalidOperationException($"Model not found: {modelId}");
                await target.ClickAsync(new() { Timeout = 5_000 });
                await page.WaitForTimeoutAsync(350);
            }
            if (thinkingId.Length > 0)
            {
                menu = await OpenModeMenuAsync(page) ?? throw new InvalidOperationException("The model picker was not found");
                var trigger = menu.Locator("gem-menu-item[value=\"thinking_level\"]").First;
                if (await trigger.CountAsync() > 0 && await Dom.IsVisibleAsync(trigger))
                {
                    await trigger.HoverAsync(new() { Timeout = 3_000 });
                    await page.WaitForTimeoutAsync(250);
                    var subId = await page.EvaluateAsync<string?>(PageScripts.Get("gemini.mark_thinking_item_script"), thinkingId);
                    if (string.IsNullOrEmpty(subId)) throw new InvalidOperationException($"Thinking level not found: {thinkingId}");
                    var level = page.Locator($"#{subId} gem-menu-item[data-live-gpt-thinking-target=\"1\"]").First;
                    if (!await Dom.IsVisibleAsync(level)) { await trigger.ClickAsync(new() { Timeout = 3_000 }); await page.WaitForTimeoutAsync(250); }
                    await level.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 3_000 });
                    await level.ClickAsync(new() { Timeout = 5_000 });
                    await page.WaitForTimeoutAsync(300);
                }
            }
        }
        finally { await CloseModeMenuAsync(page); }
        return await ListModelOptionsAsync(page);
    }

    // ------------------------------------------------------------------
    // Attachments

    public async Task ClearAttachmentsAsync(IPage page)
    {
        var buttons = page.Locator(AttachmentRemoveSelector);
        var count = Math.Min(await buttons.CountAsync(), 20);
        for (var i = 0; i < count; i++)
        {
            var button = buttons.Last;
            if (!await Dom.IsVisibleAsync(button)) break;
            await button.EvaluateAsync("element => element.click()");
            await page.WaitForTimeoutAsync(150);
        }
    }

    public async Task RemoveAttachmentAsync(IPage page, int fromEnd)
    {
        var buttons = page.Locator(AttachmentRemoveSelector);
        var count = await buttons.CountAsync();
        if (fromEnd < 0 || fromEnd >= count) return;
        await buttons.Nth(count - 1 - fromEnd).EvaluateAsync("element => element.click()");
    }

    private static async Task<string> ScreenshotUploadStateAsync(IPage page) =>
        await page.Locator(AttachmentPreviewSelector).EvaluateAllAsync<string?>(PageScripts.Get("gemini.attachment_state_script")) ?? "missing";

    private static async Task WaitForScreenshotUploadAsync(IPage page)
    {
        for (var i = 0; i < 40; i++)
        {
            var state = await ScreenshotUploadStateAsync(page);
            if (state == "failed") throw new InvalidOperationException("Screenshot upload failed");
            if (state == "ready") return;
            await page.WaitForTimeoutAsync(250);
        }
        throw new TimeoutException("Screenshot upload timed out");
    }

    public async Task WaitForScreenshotAttachmentAsync(IPage page, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var state = await ScreenshotUploadStateAsync(page);
            if (state is "pending" or "ready") return;
            if (state == "failed") throw new InvalidOperationException("Screenshot upload failed");
            await page.WaitForTimeoutAsync(200);
        }
        throw new TimeoutException("Screenshot attachment did not appear");
    }

    public async Task PasteScreenshotAsync(IPage page, byte[] webp)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        var pasted = await page.EvaluateAsync<bool>(PageScripts.Get("gemini.paste_screenshot_script"), new
        {
            name = "liveai-screenshot.webp",
            mimeType = "image/webp",
            data = Convert.ToBase64String(webp),
        });
        if (!pasted) throw new InvalidOperationException("The image input was not found");
        await page.WaitForTimeoutAsync(300);
    }

    public async Task<int> UploadScreenshotAsync(IPage page, byte[] webp, bool preserve = false, int attempts = 3)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (!preserve || attempt > 0)
            {
                if (attempt > 0) await ClearAttachmentsAsync(page);
                await PasteScreenshotAsync(page, webp);
            }
            try
            {
                await WaitForScreenshotUploadAsync(page);
                return attempt + 1;
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException && attempt < attempts - 1)
            {
                Log.Warning("Screenshot upload failed; retrying with the captured image");
            }
        }
        return attempts;
    }

    // ------------------------------------------------------------------
    // Replies

    public async Task<ResponseSnapshot> ResponseSnapshotAsync(IPage page, string? turnMarkerBefore)
    {
        var isGenerating = await Dom.IsVisibleAsync(page.Locator(StopButtonSelector).First);
        var waiting = new ResponseSnapshot(false, isGenerating, false, "", isGenerating ? "Responding…" : "Waiting for a reply…");
        var responses = page.Locator(ResponseSelector);
        if (await responses.CountAsync() == 0) return waiting;
        var response = responses.Last;
        var marker = await ResponseIdAsync(response);
        // A new reply first renders without content, so it has no id yet.
        if (marker is not null && marker == turnMarkerBefore) return waiting;
        if (marker is null && turnMarkerBefore is null) return waiting;

        var markdown = response.Locator(ResponseTextSelector).Last;
        string text = "", html = "", speech = "";
        if (await markdown.CountAsync() > 0)
        {
            (text, html, speech) = await Dom.ReadReplyContentAsync(markdown);
            // The reply's live region stays busy while tokens stream in.
            isGenerating = isGenerating || await markdown.GetAttributeAsync("aria-busy") == "true";
        }
        var links = text.Length > 0 ? await Dom.ReadLinksAsync(markdown) : [];
        var hasControls = await response.Locator(CompletionControlsSelector).CountAsync() > 0;
        return new ResponseSnapshot(true, isGenerating, hasControls, text,
            isGenerating || !hasControls ? "Responding…" : "Finishing reply…", links, html, speech);
    }

    public bool IsThinkingStatus(string status) => false;

    // ------------------------------------------------------------------
    // Dictation

    private sealed record DictationState(string State, bool Ready, string? Text, int Opened, string Error);

    private static async Task<DictationState> ReadDictationStateAsync(IPage page)
    {
        var state = await page.EvaluateAsync<JsonElement>(PageScripts.Get("gemini.dictation_state_script"),
            new object[] { DictationButtonSelector, ComposerCss, DictationIdleLabels, DictationActiveLabels });
        if (state.ValueKind != JsonValueKind.Object) return new DictationState("missing", false, null, 0, "");
        var text = state.Prop("text");
        return new DictationState(
            state.Str("state", "missing"), state.Bool("ready"),
            text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : null,
            (int)(state.Num("opened") ?? 0), state.Str("error"));
    }

    /// <summary>Click the mic button once it shows the expected state.</summary>
    private static async Task ClickDictationButtonAsync(IPage page, string expected, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var state = await ReadDictationStateAsync(page);
            if (state.State == expected && state.Ready)
            {
                try
                {
                    // A real pointer click, so the page treats it as a user gesture.
                    await page.Locator(DictationButtonSelector).Filter(new() { Visible = true }).Last
                        .ClickAsync(new() { Timeout = 1_000, Force = true });
                    return;
                }
                catch (PlaywrightTimeoutException) { } // Angular can re-render the button between polls.
            }
            await page.WaitForTimeoutAsync(100);
        }
        throw new InvalidOperationException("The dictation microphone was not found");
    }

    private static async Task<bool> WaitForDictationStateAsync(IPage page, string expected, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if ((await ReadDictationStateAsync(page)).State == expected) return true;
            await page.WaitForTimeoutAsync(100);
        }
        return false;
    }

    /// <summary>Wait for the text Gemini inserts after dictation stops.</summary>
    private static async Task<string> WaitForTranscriptAsync(IPage page, string initialText, CancellationToken ct)
    {
        var text = initialText;
        int stable = 0, idle = 0;
        var deadline = Environment.TickCount64 + DictationResultTimeoutMs;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
        {
            await page.WaitForTimeoutAsync(DictationPollMs);
            var state = await ReadDictationStateAsync(page);
            if (state.Text is null) { stable = idle = 0; continue; }
            if (state.Text == text) stable++;
            else { text = state.Text; stable = 0; }
            idle = state.State == "idle" ? idle + 1 : 0;
            // Nothing heard leaves the composer unchanged; give the transcript a moment.
            if (idle >= 1 && stable >= 2 && (text != initialText || idle >= 4)) return text;
        }
        return text;
    }

    public async Task StartDictationAsync(IPage page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Headless windows cannot show the permission prompt; the user asked to dictate here.
        try { await page.Context.GrantPermissionsAsync(["microphone"], new() { Origin = "https://gemini.google.com" }); }
        catch (PlaywrightException error) { Log.Debug($"Could not grant the Gemini microphone permission: {error.Message}"); }
        var hooked = await page.EvaluateAsync<bool>(PageScripts.Get("gemini.dictation_hook_script"));
        var openedBefore = (await ReadDictationStateAsync(page)).Opened;
        if (hooked) await page.EvaluateAsync("() => { window.__liveGptDictation.error = ''; }");
        await ClickDictationButtonAsync(page, "idle", ct);
        // Gemini records from the moment the microphone opens, before "Stop dictation" shows.
        var deadline = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var state = await ReadDictationStateAsync(page);
            if (state.State is "listening" or "connecting" || state.Opened > openedBefore) return;
            if (state.Error.Length > 0) throw new InvalidOperationException($"The microphone is not available ({state.Error})");
            await page.WaitForTimeoutAsync(50);
        }
        throw new InvalidOperationException("The browser did not start listening");
    }

    /// <summary>Press Stop on a running dictation; return whether one was running.</summary>
    private static async Task<bool> StopActiveDictationAsync(IPage page, CancellationToken ct)
    {
        var state = (await ReadDictationStateAsync(page)).State;
        if (state == "connecting")
        {
            // Stop appears once Gemini's speech server connects.
            if (!await WaitForDictationStateAsync(page, "listening", 10_000, ct))
                throw new InvalidOperationException("The dictation Stop button did not appear");
            state = "listening";
        }
        if (state != "listening") return false;
        await ClickDictationButtonAsync(page, "listening", ct);
        return true;
    }

    public async Task<bool> CancelExistingDictationAsync(IPage page, CancellationToken ct)
    {
        if ((await ReadDictationStateAsync(page)).State is not ("listening" or "connecting")) return false;
        Log.Info("Stopping stale Gemini dictation before starting");
        await StopActiveDictationAsync(page, ct);
        if (!await WaitForDictationStateAsync(page, "idle", 5_000, ct))
            throw new InvalidOperationException("The previous dictation did not stop");
        await WaitForTranscriptAsync(page, (await ReadDictationStateAsync(page)).Text ?? "", ct);
        return true;
    }

    public async Task<string> FinishDictationAsync(IPage page, string initialText, CancellationToken ct)
    {
        initialText = initialText.Trim();
        if (!await StopActiveDictationAsync(page, ct)) throw new InvalidOperationException("The dictation Stop button was not found");
        return await WaitForTranscriptAsync(page, initialText, ct);
    }

    public async Task<string> CancelDictationAsync(IPage page, string initialText, CancellationToken ct)
    {
        // Gemini has no cancel: stop, let the transcript land, then restore the earlier text.
        if (await StopActiveDictationAsync(page, ct)) await WaitForTranscriptAsync(page, initialText.Trim(), ct);
        await SetComposerTextAsync(page, initialText);
        return initialText.Trim();
    }

    public Task<bool> ClickReadAloudAsync(IPage page) => Task.FromResult(false);
}
