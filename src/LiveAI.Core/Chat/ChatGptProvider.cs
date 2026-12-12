using System.Text.Json;
using System.Text.RegularExpressions;
using LiveAI.Core.Diagnostics;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

/// <summary>Drives the chatgpt.com web UI: composer, attachments, dictation, replies.</summary>
public sealed partial class ChatGptProvider : IChatProvider
{
    public string Id => "chatgpt";
    public string DisplayName => "ChatGPT";
    public string HomeUrl => "https://chatgpt.com/";
    public Capability Capabilities => Capability.ImageUpload | Capability.Dictation | Capability.ReadAloud;

    public const string AssistantTurnSelector =
        "[data-testid^=\"conversation-turn-\"][data-turn=\"assistant\"], " +
        "[data-turn-key]:has([data-chatgpt-search-unit-key$=\":assistant\"]), " +
        "[data-turn-key]:has([data-markdown-text-style=\"assistant-message\"])";

    public const string ComposerSelector =
        "form[data-thread-find-composer=\"true\"]:visible [data-composer-markdown][contenteditable=\"true\"][role=\"textbox\"]:visible, " +
        "[data-composer-surface=\"true\"]:visible #prompt-textarea[contenteditable=\"true\"]:visible, " +
        "[data-composer-surface=\"true\"]:visible [contenteditable=\"true\"][role=\"textbox\"]:visible, " +
        "[data-composer-markdown][contenteditable=\"true\"][role=\"textbox\"]:visible, " +
        "#prompt-textarea[contenteditable=\"true\"]:visible, " +
        "textarea[name=\"prompt-textarea\"]:visible";

    private const int PromptAcceptTimeoutMs = 10_000;
    private const int RecentChatLimit = 12;
    private const int DictationResultTimeoutMs = 20_000;
    private const int DictationPollMs = 200;

    private const string UserMessageCountScript =
        "() => document.querySelectorAll('[data-message-author-role=\"user\"]').length";

    private const string UsageLimitBannerSelector =
        "form[data-thread-find-composer=\"true\"] aside[role=\"status\"]:visible, " +
        "form aside[role=\"status\"]:visible, " +
        "[data-above-composer-portal] [role=\"status\"]:visible, " +
        "[role=\"alert\"]:visible";

    [GeneratedRegex(
        @"(?:reached|hit|exceeded)[^.!?\n]{0,120}\blimit\b" +
        @"|\b(?:usage|message|rate) limit (?:reached|exceeded)\b" +
        @"|\bout of (?:usage|credits)\b" +
        // A conversation that is too long: "You've reached the maximum length for this conversation".
        @"|\bmaximum (?:length|context)\b[^.!?\n]{0,60}\bconversation\b" +
        @"|(?:对话|對話|聊天).{0,20}(?:最大长度|最大長度|长度上限|長度上限)" +
        @"|(?:最大长度|最大長度|长度上限|長度上限).{0,20}(?:对话|對話|聊天)" +
        @"|\b(?:no|not enough|insufficient) credits\b" +
        @"|(?:已达到|已達到|已达|已達|达到|達到|超出|超过|超過).{0,60}(?:上限|限额|限額)" +
        @"|(?:额度|額度|次数|次數|点数|點數).{0,20}(?:用尽|用盡|不足)",
        RegexOptions.IgnoreCase)]
    private static partial Regex UsageLimitPattern();

    private static readonly string MoreActionsSelector = Dom.Labels("button", "More actions", "更多操作");

    private const string StopButtonSelector =
        "button[data-testid=\"stop-button\"]:visible, " +
        "button[aria-label=\"Stop generating\"]:visible, " +
        "button[aria-label=\"停止生成\"]:visible, " +
        "button[aria-label=\"停止產生\"]:visible, " +
        "form[data-thread-find-composer=\"true\"] button[aria-label=\"Stop\"]:visible, " +
        "form[data-thread-find-composer=\"true\"] button[aria-label=\"停止\"]:visible";

    private static readonly string ReadAloudSelector =
        "button[data-testid=\"voice-play-turn-action-button\"], " + Dom.Labels("button", "Read aloud", "朗读", "朗讀");

    private static readonly string ReadAloudMenuSelector = string.Join(", ",
        from role in new[] { "menuitem", "menuitemradio" }
        from label in new[] { "Read aloud", "朗读", "朗讀" }
        select $"[role=\"{role}\"]:visible:has-text(\"{label}\")");

    private static readonly string[] DictationStartSelectors =
    [
        "button[aria-label=\"Dictate\"]",
        "button[aria-label=\"Start dictation\"]",
        Dom.Labels("button", "听写", "聽寫", "开始听写", "開始聽寫"),
        "button[data-testid=\"composer-speech-button\"]",
        "button[data-testid=\"dictation-button\"]",
    ];

    private static readonly string[] DictationEndSelectors =
    [
        "button[aria-label=\"Submit dictation\"]",
        "button[aria-label=\"Stop dictation\"]",
        "button[aria-label=\"Finish dictation\"]",
        "button[aria-label=\"Stop recording\"]",
        "button[data-testid=\"composer-dictation-done-button\"]",
        "button[data-testid=\"dictation-done-button\"]",
        Dom.Labels("button", "提交听写", "提交聽寫", "停止听写", "停止聽寫", "结束听写", "結束聽寫", "停止录音", "停止錄音"),
        // Generic completion buttons stay confined to the composer, after the dedicated controls.
        "form button[aria-label=\"Done\"]",
        "form button:text-is(\"Done\")",
        Dom.Labels("form button", "完成"),
        "form button:text-is(\"完成\")",
    ];

    private static readonly string[] DictationCancelSelectors =
    [
        "button[aria-label=\"Cancel dictation\"]",
        "button[aria-label=\"Cancel recording\"]",
        "button[aria-label*=\"cancel\" i][aria-label*=\"dictation\" i]",
        "button[aria-label*=\"cancel\" i][aria-label*=\"record\" i]",
        "button[data-testid=\"composer-dictation-cancel-button\"]",
        "button[data-testid=\"dictation-cancel-button\"]",
        "button[data-testid*=\"dictation\"][data-testid*=\"cancel\"]",
        "form button:text-is(\"Cancel\")",
        Dom.Labels("button", "取消听写", "取消聽寫", "取消录音", "取消錄音"),
        "form button:text-is(\"取消\")",
    ];

    private static readonly HashSet<string> AuthHosts =
        ["auth.openai.com", "auth0.openai.com", "accounts.google.com", "login.microsoftonline.com"];

    private const string ModelPickerButtonSelector =
        "button[aria-label=\"Select ChatGPT model\"]:visible, " +
        "button[aria-label*=\"ChatGPT model\" i]:visible, " +
        "button[aria-label*=\"选择 ChatGPT 模型\"]:visible, " +
        "button[aria-label*=\"選擇 ChatGPT 模型\"]:visible, " +
        "button[data-testid=\"model-switcher-dropdown-button\"]:visible";

    private const string ModelMenuSelector =
        "[role=\"menu\"]:has([data-model-picker-view]):visible, [role=\"menu\"][class*=\"ModelPicker\"]:visible";

    private static string ReadModelMenuScript => PageScripts.Get("chatgpt.read_chatgpt_model_menu_script");

    private readonly Dictionary<(int, int), IReadOnlyList<ThinkingOption>> _cachedEffortLevels = new();

    public bool MatchesUrl(string url) => ChatProviders.IdForUrl(url) == Id;

    public async Task<bool?> IsLoggedInAsync(IPage page)
    {
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var uri)) return null;
        if (AuthHosts.Contains(uri.Host) || uri.AbsolutePath.StartsWith("/auth/")) return false;
        if (!MatchesUrl(page.Url)) return null;
        try
        {
            var result = await page.EvaluateAsync<JsonElement>(PageScripts.Get("chatgpt.chatgpt_login_check_script"));
            return result.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        }
        catch (PlaywrightException) { return null; }
    }

    // ------------------------------------------------------------------
    // Prompting

    public async Task SendAsync(IPage page, string text, byte[]? screenshotWebp, bool preserveAttachments, CancellationToken ct)
    {
        var usage = await UsageLimitMessageAsync(page);
        if (usage.Length > 0) throw new UsageLimitException(usage);
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        if (!preserveAttachments) await ClearAttachmentsAsync(page);
        await composer.FillAsync(text);
        var uploadAttemptsLeft = 3;
        if (screenshotWebp is not null)
            uploadAttemptsLeft -= await UploadScreenshotAsync(page, screenshotWebp, preserveAttachments);
        else if (preserveAttachments && await ScreenshotUploadStateAsync(page) != "missing")
            await WaitForScreenshotUploadAsync(page);

        // Project side panes can coexist with a background composer: use the form we filled.
        var form = composer.Locator("xpath=ancestor::form[1]");
        var sendButton = form.Locator(
            "button[data-testid=\"send-button\"]:visible, " +
            "button#composer-submit-button[type=\"submit\"]:visible, " +
            "button[type=\"submit\"]:visible").First;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await sendButton.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
                var userMessages = await page.EvaluateAsync<int>(UserMessageCountScript);
                await Dom.ClickWhenReadyAsync(page, sendButton);
                // Clicking a usable button does not prove ChatGPT accepted the prompt.
                await WaitForPromptAcceptedAsync(page, userMessages);
                return;
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException && attempt < 2)
            {
                usage = await UsageLimitMessageAsync(page);
                if (usage.Length > 0) throw new UsageLimitException(usage);
                if (await ScreenshotUploadStateAsync(page) != "failed") throw;
                if (screenshotWebp is null || uploadAttemptsLeft <= 0 || await ReadComposerTextAsync(page) != text.Trim())
                    throw new InvalidOperationException("Screenshot upload failed");
                await ClearAttachmentsAsync(page);
                uploadAttemptsLeft -= await UploadScreenshotAsync(page, screenshotWebp, attempts: uploadAttemptsLeft);
            }
        }
    }

    private static async Task WaitForPromptAcceptedAsync(IPage page, int userMessagesBefore)
    {
        // Poll from here, not with WaitForFunction: in-page timers are throttled in background tabs.
        var deadline = Environment.TickCount64 + PromptAcceptTimeoutMs;
        var script = PageScripts.Get("chatgpt.prompt_accepted_script");
        while (true)
        {
            var accepted = await page.EvaluateAsync<JsonElement>(script, userMessagesBefore);
            if (accepted.ValueKind == JsonValueKind.String && accepted.GetString() == "failed")
                throw new TimeoutException("Screenshot upload failed before the prompt was accepted");
            if (accepted.ValueKind == JsonValueKind.True) return;
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new TimeoutException($"ChatGPT did not accept the prompt within {PromptAcceptTimeoutMs} ms");
            await Task.Delay((int)Math.Min(100, remaining));
        }
    }

    private static async Task<string?> TurnIdAsync(ILocator turn, float? timeout = null)
    {
        var options = new LocatorGetAttributeOptions { Timeout = timeout };
        return NullIfEmpty(await turn.GetAttributeAsync("data-turn-id", options))
            ?? NullIfEmpty(await turn.GetAttributeAsync("data-testid", options))
            ?? NullIfEmpty(await turn.GetAttributeAsync("data-turn-key", options));
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public Task<bool> StopGeneratingAsync(IPage page) => Dom.ClickIfReadyAsync(page.Locator(StopButtonSelector));

    public Task<bool> IsGeneratingAsync(IPage page) => Dom.IsVisibleAsync(page.Locator(StopButtonSelector).First);

    public Task<bool> DismissBlockingPopupAsync(IPage page) => Task.FromResult(false);

    public async Task<string?> TurnMarkerAsync(IPage page)
    {
        var turns = page.Locator(AssistantTurnSelector);
        return await turns.CountAsync() == 0 ? null : await TurnIdAsync(turns.Last);
    }

    public async Task<string> UsageLimitMessageAsync(IPage page)
    {
        var messages = await page.Locator(UsageLimitBannerSelector).EvaluateAllAsync<JsonElement>("""
            elements => elements.map(element => {
                const clone = element.cloneNode(true);
                clone.querySelectorAll('button, [role="button"], [aria-hidden="true"]').forEach(node => node.remove());
                clone.querySelectorAll('h1, h2, h3, h4, p, div').forEach(node => node.append(' '));
                return clone.textContent || '';
            })
            """);
        foreach (var message in messages.Items())
        {
            var text = message.ValueKind == JsonValueKind.String ? message.GetString() ?? "" : "";
            if (UsageLimitPattern().IsMatch(text))
                return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        return "";
    }

    // ------------------------------------------------------------------
    // Composer

    public async Task ClearComposerAsync(IPage page)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        await composer.FillAsync("");
    }

    public Task SetComposerTextAsync(IPage page, string text) =>
        page.Locator(ComposerSelector).First.FillAsync(text, new() { Timeout = 5_000 });

    public async Task<string> ReadComposerTextAsync(IPage page)
    {
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = DictationResultTimeoutMs });
        var text = await composer.EvaluateAsync<string?>(
            "element => typeof element.value === 'string' ? element.value : element.innerText || element.textContent || ''");
        return (text ?? "").Trim();
    }

    // ------------------------------------------------------------------
    // Attachments

    public async Task ClearAttachmentsAsync(IPage page)
    {
        var removeButtons = AttachmentRemoveButtons(page);
        var count = Math.Min(await removeButtons.CountAsync(), 20);
        for (var i = 0; i < count; i++)
        {
            var button = removeButtons.Last;
            if (!await Dom.IsVisibleAsync(button)) break;
            // Removal controls can be opacity-zero until hover.
            await button.EvaluateAsync("element => element.click()");
            await page.WaitForTimeoutAsync(100);
        }
    }

    public async Task RemoveAttachmentAsync(IPage page, int fromEnd)
    {
        var removeButtons = AttachmentRemoveButtons(page);
        var count = await removeButtons.CountAsync();
        if (fromEnd < 0 || fromEnd >= count) return;
        await removeButtons.Nth(count - 1 - fromEnd).EvaluateAsync("element => element.click()");
    }

    private static ILocator AttachmentRemoveButtons(IPage page) =>
        page.Locator(
            "button[aria-label=\"Remove file\"], button[aria-label=\"Remove attachment\"], button[aria-label=\"Remove image\"], " +
            Dom.Labels("button", "移除文件", "删除文件", "移除附件", "删除附件", "移除图片", "删除图片",
                "移除檔案", "刪除檔案", "刪除附件", "移除圖片", "刪除圖片") + ", " +
            "button[data-testid*=\"remove\"][data-testid*=\"file\"], " +
            "button[data-testid*=\"remove\"][data-testid*=\"attachment\"], " +
            "[data-composer-attachments] button[aria-label^=\"Remove \"], " +
            "[data-composer-attachments] button[aria-label^=\"移除\"], " +
            "[data-composer-attachments] button[aria-label^=\"删除\"]");

    private static async Task<string> ScreenshotUploadStateAsync(IPage page) =>
        await page.Locator("[data-composer-attachments]:visible, form [class*=\"group/composer-attachment\"]:visible")
            .EvaluateAllAsync<string>("""
                elements => {
                    if (!elements.length || elements.every(element =>
                        element.matches('[data-composer-attachments]')
                        && !element.childElementCount && !element.textContent.trim()
                    )) return 'missing';
                    const text = elements.map(element => element.textContent || '').join(' ');
                    if (/upload failed|failed to upload|上传失败|上傳失敗/i.test(text)) return 'failed';
                    if (/uploading|正在上传|正在上傳/i.test(text) || elements.some(element =>
                        element.querySelector('[role="progressbar"], [aria-busy="true"]')
                    )) return 'pending';
                    const images = elements.flatMap(element => [...element.querySelectorAll('img')]);
                    const form = elements[0].closest('form');
                    const send = form?.querySelector('button[type="submit"], button[data-testid="send-button"]');
                    if (send && (send.disabled || send.closest('[aria-disabled="true"]'))) return 'pending';
                    return images.some(img => img.complete && img.naturalWidth > 0) ? 'ready' : 'pending';
                }
                """);

    private async Task WaitForScreenshotUploadAsync(IPage page)
    {
        for (var i = 0; i < 40; i++)
        {
            var usage = await UsageLimitMessageAsync(page);
            if (usage.Length > 0) throw new UsageLimitException(usage);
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
            var usage = await UsageLimitMessageAsync(page);
            if (usage.Length > 0) throw new UsageLimitException(usage);
            var state = await ScreenshotUploadStateAsync(page);
            if (state is "pending" or "ready") return;
            if (state == "failed") throw new InvalidOperationException("Screenshot upload failed");
            await page.WaitForTimeoutAsync(200);
        }
        throw new TimeoutException("Screenshot attachment did not appear");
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

    public async Task PasteScreenshotAsync(IPage page, byte[] webp)
    {
        var inputs = page.Locator("input[type=\"file\"][accept*=\"image\"], input[type=\"file\"]");
        if (await inputs.CountAsync() == 0) throw new InvalidOperationException("The image input was not found");
        await inputs.Last.SetInputFilesAsync(
            new FilePayload { Name = "liveai-screenshot.webp", MimeType = "image/webp", Buffer = webp },
            new() { Timeout = 10_000 });
        await page.WaitForTimeoutAsync(500);
    }

    // ------------------------------------------------------------------
    // Dictation

    /// <summary>Click a ready dictation control even while its layout is animating.</summary>
    private async Task<bool> ClickDictationControlAsync(IPage page, ILocator button, CancellationToken ct, bool allowIdle = false)
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ready = await button.EvaluateAsync<bool>("""
                    element => !!element.getClientRects().length && !element.disabled
                        && !element.closest('[inert], [aria-disabled="true"]')
                        && element.getAttribute('aria-busy') !== 'true'
                    """, null, new() { Timeout = 500 });
                if (ready)
                {
                    ct.ThrowIfCancellationRequested();
                    // Force skips the layout-stability wait but keeps a real pointer click,
                    // which the page needs to open the microphone.
                    await button.ClickAsync(new() { Timeout = 1_000, Force = true });
                    return true;
                }
            }
            catch (PlaywrightTimeoutException) { }
            if (allowIdle)
            {
                var (text, idle) = await DictationResultSnapshotAsync(page);
                if (text is not null && idle) return false;
            }
            await page.WaitForTimeoutAsync(100);
        }
        throw new InvalidOperationException("The dictation control is not ready");
    }

    public async Task StartDictationAsync(IPage page, CancellationToken ct)
    {
        var button = await FirstVisibleAsync(page, DictationStartSelectors, 5_000, ct)
            ?? throw new InvalidOperationException("The dictation microphone was not found");
        await ClickDictationControlAsync(page, button, ct);
        _ = await FirstVisibleAsync(page, DictationEndSelectors, 10_000, ct)
            ?? throw new InvalidOperationException("The browser did not start listening");
    }

    public async Task<bool> CancelExistingDictationAsync(IPage page, CancellationToken ct)
    {
        ILocator? cancel = null;
        foreach (var selector in DictationCancelSelectors)
        {
            var candidate = page.Locator(selector).Filter(new() { Visible = true }).Last;
            if (await Dom.IsVisibleAsync(candidate)) { cancel = candidate; break; }
        }
        if (cancel is null) return false;
        Log.Info("Cancelling stale ChatGPT dictation before starting");
        if (!await ClickDictationControlAsync(page, cancel, ct, allowIdle: true)) return false;
        if (!await WaitForDictationControlsHiddenAsync(page, ct))
            throw new InvalidOperationException("The previous dictation did not cancel");
        return true;
    }

    public async Task<string> CancelDictationAsync(IPage page, string initialText, CancellationToken ct)
    {
        var button = await FirstVisibleAsync(page, DictationCancelSelectors, 2_000, ct)
            ?? await FirstVisibleAsync(page, DictationEndSelectors, 2_000, ct)
            ?? throw new InvalidOperationException("The dictation Cancel button was not found");
        await ClickDictationControlAsync(page, button, ct);
        if (!await WaitForDictationControlsHiddenAsync(page, ct))
            throw new InvalidOperationException("Dictation did not cancel");
        var composer = page.Locator(ComposerSelector).First;
        await composer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        await composer.FillAsync(initialText);
        return initialText.Trim();
    }

    private static async Task<bool> WaitForDictationControlsHiddenAsync(IPage page, CancellationToken ct)
    {
        var all = DictationCancelSelectors.Concat(DictationEndSelectors).ToArray();
        for (var i = 0; i < 50; i++)
        {
            ct.ThrowIfCancellationRequested();
            var anyVisible = false;
            foreach (var selector in all)
                if (await Dom.IsVisibleAsync(page.Locator(selector).Filter(new() { Visible = true }).Last)) { anyVisible = true; break; }
            if (!anyVisible) return true;
            await page.WaitForTimeoutAsync(100);
        }
        return false;
    }

    public async Task<string> FinishDictationAsync(IPage page, string initialText, CancellationToken ct)
    {
        var button = await FirstVisibleAsync(page, DictationEndSelectors, 5_000, ct)
            ?? throw new InvalidOperationException("The dictation Done button was not found");
        await ClickDictationControlAsync(page, button, ct);

        initialText = initialText.Trim();
        var text = initialText;
        int stable = 0, ready = 0;
        var deadline = Environment.TickCount64 + DictationResultTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(DictationPollMs);
            var (current, idle) = await DictationResultSnapshotAsync(page);
            if (current is null) { stable = ready = 0; continue; }
            if (current == text) stable++;
            else { text = current; stable = 0; }
            ready = idle ? ready + 1 : 0;
            if (stable >= 2 && (text != initialText || ready >= 2)) return text;
        }
        return text;
    }

    private static async Task<(string? Text, bool Ready)> DictationResultSnapshotAsync(IPage page)
    {
        // Read text and controls together, in one round trip.
        var controls = string.Join(", ",
            DictationStartSelectors.Concat(DictationCancelSelectors).Concat(DictationEndSelectors)
                .SelectMany(group => group.Split(", "))
                .Select(selector => selector + ":visible"));
        var snapshot = await page.Locator($"{ComposerSelector}, {controls}").EvaluateAllAsync<JsonElement>("""
            (elements, startSelector) => {
                const composer = elements.find(element => element.matches('textarea, [contenteditable="true"]'));
                const start = elements.find(element => element.matches(startSelector));
                const active = elements.some(element => element.matches('button') && !element.matches(startSelector));
                return {
                    text: composer ? (typeof composer.value === 'string'
                        ? composer.value : composer.innerText || composer.textContent || '') : null,
                    ready: !!start && !active && !start.disabled
                        && start.getAttribute('aria-disabled') !== 'true'
                        && start.getAttribute('aria-busy') !== 'true'
                };
            }
            """, string.Join(", ", DictationStartSelectors));
        var textElement = snapshot.Prop("text");
        var text = textElement.ValueKind == JsonValueKind.String ? textElement.GetString()!.Trim() : null;
        return (text, snapshot.Bool("ready"));
    }

    private static async Task<ILocator?> FirstVisibleAsync(IPage page, string[] selectors, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var selector in selectors)
            {
                var locator = page.Locator(selector).Filter(new() { Visible = true }).Last;
                if (await Dom.IsVisibleAsync(locator)) return locator;
            }
            await page.WaitForTimeoutAsync(100);
        }
        return null;
    }

    // ------------------------------------------------------------------
    // Replies

    public async Task<ResponseSnapshot> ResponseSnapshotAsync(IPage page, string? turnMarkerBefore)
    {
        var usage = await UsageLimitMessageAsync(page);
        if (usage.Length > 0) return new ResponseSnapshot(false, false, false, "", usage, ErrorMessage: usage);
        if (await ScreenshotUploadStateAsync(page) == "failed")
            return new ResponseSnapshot(false, false, false, "", "Screenshot upload failed", ErrorMessage: "Screenshot upload failed");

        var turns = page.Locator(AssistantTurnSelector);
        var turnCount = await turns.CountAsync();
        var stopButton = page.Locator(
            "button[data-testid=\"stop-button\"], " + Dom.Labels("button", "Stop generating", "停止生成", "停止產生") + ", " +
            Dom.Labels("form[data-thread-find-composer=\"true\"] button", "Stop", "停止")).First;
        var isGenerating = await Dom.IsVisibleAsync(stopButton);
        var visibleLabel = PageScripts.Get("chatgpt.visible_label_script");
        var liveLabels = await page.Locator("[data-request-input-activity-root] [role=\"status\"]:visible")
            .EvaluateAllAsync<JsonElement>(visibleLabel);
        var activityLabels = await page.Locator("[data-turn-key]").Last.Locator(
            "[data-d-component=\"shimmer-text\"]:visible, " +
            "[class*=\"cadencedShimmer-\"][class*=\"cadencedShimmerActive-\"]:visible").EvaluateAllAsync<JsonElement>(visibleLabel);
        var liveStatus = "";
        foreach (var label in liveLabels.Items().Reverse())
        {
            var status = ActivityStatus(CollapseRepeatedLabel(label.GetString() ?? ""), true);
            if (status != "Responding…") { liveStatus = status; break; }
        }
        // Explicit activity labels; keep them verbatim in any language.
        foreach (var label in activityLabels.Items().Reverse())
        {
            var activity = label.ValueKind == JsonValueKind.String ? label.GetString() ?? "" : "";
            if (activity.Trim().Length > 0) { liveStatus = CollapseRepeatedLabel(activity); break; }
        }
        isGenerating = isGenerating || liveStatus.Length > 0;
        var waitingStatus = liveStatus.Length > 0 ? liveStatus : isGenerating ? "Responding…" : "Waiting for a reply…";
        var waiting = new ResponseSnapshot(false, isGenerating, false, "", waitingStatus);
        if (turnCount == 0) return waiting;

        var turn = turns.Last;
        var marker = await TurnIdAsync(turn, 1_000);
        var isLatest = await turn.EvaluateAsync<bool>("""
            element => {
                const turns = element.ownerDocument.querySelectorAll('[data-turn-key], [data-testid^="conversation-turn-"]');
                const latest = turns[turns.length - 1];
                return !latest || latest === element || latest.contains(element);
            }
            """);
        // The last assistant match can be an older, remounted reply while the new turn
        // only holds the user message and search activity.
        if (marker == turnMarkerBefore || !isLatest) return waiting;

        // Thinking summaries share the markdown style in a muted tone; exclude them.
        const string exclude = ":not([class~=\"group/activity-header\"] *):not([class~=\"group/agent-activity\"] *)" +
                               ":not([data-markdown-text-tone=\"tertiary\"]):not([data-markdown-text-tone=\"tertiary\"] *)";
        var markdown = turn.Locator(string.Join(", ",
            new[]
            {
                ".markdown", "[data-message-author-role=\"assistant\"] .prose",
                "[data-markdown-text-style=\"assistant-message\"]",
                "[data-markdown-copy=\"contents\"]:has([data-dil-message-id])",
            }.Select(selector => selector + exclude))).Last;
        var hasMarkdown = await markdown.CountAsync() > 0;
        var (text, html, speech) = await Dom.ReadReplyContentAsync(hasMarkdown ? markdown : turn);
        if (!hasMarkdown)
        {
            text = ResponseTextFromTurn(text);
            speech = ResponseTextFromTurn(speech);
        }
        var completionControls = turn.Locator(
            "button[data-testid=\"copy-turn-action-button\"], " +
            Dom.Labels("button", "Copy response", "复制回复", "複製回覆") + ", " + MoreActionsSelector + ", " +
            Dom.Labels(".turn-action-controls button", "Copy", "复制", "複製"));
        var links = await Dom.ReadLinksAsync(turn);
        return new ResponseSnapshot(
            true, isGenerating, await completionControls.CountAsync() > 0, text,
            liveStatus.Length > 0 ? liveStatus : isGenerating ? "Responding…" : "Finishing reply…",
            links, html, speech);
    }

    private static readonly HashSet<string> ActionLabels =
    [
        "copy response", "rate response", "share", "switch model", "more actions",
        "chatgpt 说：", "chatgpt 說：", "复制回复", "複製回覆", "评价回复", "評價回覆",
        "分享", "切换模型", "切換模型", "更多操作",
    ];

    private static string ResponseTextFromTurn(string turnText) =>
        string.Join('\n', turnText.Split('\n').Where(line => !ActionLabels.Contains(line.Trim().ToLowerInvariant()))).Trim();

    /// <summary>"ThinkingThinking" (a label repeated by an animation layer) becomes "Thinking".</summary>
    internal static string CollapseRepeatedLabel(string label)
    {
        var text = label.Trim();
        foreach (var count in new[] { 3, 2 })
        {
            if (text.Length % count != 0) continue;
            var part = text[..(text.Length / count)];
            if (part.Trim().Length >= 2 && string.Concat(Enumerable.Repeat(part, count)) == text) return part.Trim();
        }
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var half = words.Length / 2;
        if (half > 0 && words.Length % 2 == 0 && words.Take(half).SequenceEqual(words.Skip(half)))
            return string.Join(' ', words.Take(half));
        return text;
    }

    public bool IsThinkingStatus(string status) =>
        status.Trim().TrimEnd('.', '…', '。', ' ').ToLowerInvariant() is "thinking" or "正在思考" or "思考中";

    private static readonly string[] ActivityWords =
    [
        "searching", "browsing", "looking up", "reading", "analyzing", "thinking",
        "搜索", "搜尋", "浏览", "瀏覽", "查找", "阅读", "閱讀", "分析", "思考",
    ];

    private static string ActivityStatus(string turnText, bool isGenerating)
    {
        if (!isGenerating) return "Finishing reply…";
        foreach (var line in turnText.Split('\n'))
        {
            var label = line.Trim();
            if (label.Length is > 0 and <= 100 && ActivityWords.Any(word => label.ToLowerInvariant().Contains(word)))
                return label;
        }
        return "Responding…";
    }

    // ------------------------------------------------------------------
    // Projects and recent chats

    public async Task<Destinations> ListDestinationsAsync(IPage page)
    {
        var found = await page.EvaluateAsync<JsonElement>(PageScripts.Get("chatgpt.destinations_script"), RecentChatLimit);
        List<Destination> Read(IEnumerable<JsonElement> items) => items
            .Select(item => (Title: item.Str("title"), Url: item.Str("url"), Item: item))
            .Where(item => MatchesUrl(item.Url))
            .Select(item => new Destination(item.Title.Length > 0 ? item.Title : item.Url, item.Url,
                item.Item.TryGetProperty("chats", out _) ? Read(item.Item.Items("chats")) : null))
            .ToList();
        return new Destinations(Read(found.Items("projects")), Read(found.Items("chats")));
    }

    public bool IsConversationUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && MatchesUrl(url) && uri.AbsolutePath.Contains("/c/", StringComparison.Ordinal);

    // The history script runs every reply through the live reply reader, so both render alike.
    private static string HistoryScript => PageScripts.Get("chatgpt.history_script")
        .Replace("__READ_CONTENT__", PageScripts.ResponseContent.Trim(), StringComparison.Ordinal);

    public async Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(IPage page)
    {
        var found = await page.EvaluateAsync<JsonElement>(HistoryScript);
        return found.Items()
            .Select(item => new ChatMessage(item.Str("role"), item.Str("text"), item.Str("html"), (int)(item.Num("images") ?? 0),
                item.Items("pictures").Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "")
                    .Where(p => p.Length > 0).ToList()))
            .ToList();
    }

    public async Task OpenDestinationAsync(IPage page, string url)
    {
        if (!MatchesUrl(url)) throw new ArgumentException($"Not a ChatGPT address: {url}");
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
    }

    // ------------------------------------------------------------------
    // Model and thinking effort

    private static string EffortLabel(string status, string toggleLabel, int step)
    {
        var head = Regex.Split(status.Trim(), "[,，]", RegexOptions.None)[0].Trim();
        if (head.Length > 0) return head;
        var lines = toggleLabel.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        return lines.Count > 0 ? lines[^1] : step.ToString();
    }

    private static async Task<ILocator?> OpenModelMenuAsync(IPage page)
    {
        var menu = page.Locator(ModelMenuSelector).First;
        if (await Dom.IsVisibleAsync(menu)) return menu;
        var button = page.Locator(ModelPickerButtonSelector).First;
        if (!await Dom.IsVisibleAsync(button)) return null;
        await button.ClickAsync(new() { Timeout = 3_000 });
        await menu.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 3_000 });
        await page.WaitForTimeoutAsync(150);
        return menu;
    }

    private static async Task CloseModelMenuAsync(IPage page)
    {
        try
        {
            if (await Dom.IsVisibleAsync(page.Locator(ModelMenuSelector).First))
            {
                await page.Keyboard.PressAsync("Escape");
                await page.WaitForTimeoutAsync(150);
            }
        }
        catch (PlaywrightException) { }
    }

    private static int SliderValue(JsonElement slider, string name, int fallback) =>
        (int?)slider.Num(name) ?? fallback;

    private async Task<IReadOnlyList<ThinkingOption>> ReadEffortLevelsAsync(IPage page, JsonElement slider, string status, string toggleLabel)
    {
        var min = SliderValue(slider, "min", 0);
        var max = SliderValue(slider, "max", 0);
        var now = SliderValue(slider, "now", min);
        if (max < min) return [];
        var key = (min, max);
        if (_cachedEffortLevels.TryGetValue(key, out var cached))
        {
            var current = EffortLabel(status, toggleLabel, now);
            var updated = cached.Select(option => option.Id == now.ToString() ? option with { Label = current } : option).ToList();
            _cachedEffortLevels[key] = updated;
            return updated;
        }
        var control = page.Locator("[data-reasoning-slider=\"true\"]").First;
        if (!await Dom.IsVisibleAsync(control)) return [new ThinkingOption(now.ToString(), EffortLabel(status, toggleLabel, now))];

        // Walk the slider once to learn each step's label, then put it back.
        await control.FocusAsync();
        for (var i = 0; i < max - min + 2; i++) { await page.Keyboard.PressAsync("ArrowLeft"); await page.WaitForTimeoutAsync(80); }
        var steps = new Dictionary<int, string>();
        for (var step = min; step <= max; step++)
        {
            var read = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
            var currentSlider = read.Prop("slider");
            if (currentSlider.ValueKind == JsonValueKind.Object)
            {
                var value = SliderValue(currentSlider, "now", step);
                steps[value] = EffortLabel(read.Str("status"), read.Str("toggleLabel"), value);
            }
            if (step < max) { await page.Keyboard.PressAsync("ArrowRight"); await page.WaitForTimeoutAsync(80); }
        }
        var after = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
        var position = after.Prop("slider").ValueKind == JsonValueKind.Object ? SliderValue(after.Prop("slider"), "now", max) : max;
        var direction = now > position ? "ArrowRight" : "ArrowLeft";
        for (var i = 0; i < Math.Abs(now - position); i++) { await page.Keyboard.PressAsync(direction); await page.WaitForTimeoutAsync(80); }

        var options = Enumerable.Range(min, max - min + 1)
            .Select(index => new ThinkingOption(index.ToString(), steps.GetValueOrDefault(index, index.ToString())))
            .ToList();
        _cachedEffortLevels[key] = options;
        return options;
    }

    public async Task<ModelPickerState> ListModelOptionsAsync(IPage page)
    {
        if (await OpenModelMenuAsync(page) is null) return ModelPickerState.Empty;
        JsonElement raw;
        IReadOnlyList<ThinkingOption> efforts = [];
        string selectedThinkingId = "", selectedThinkingLabel = "";
        try
        {
            raw = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
            if (raw.ValueKind != JsonValueKind.Object) return ModelPickerState.Empty;
            var slider = raw.Prop("slider");
            if (slider.ValueKind == JsonValueKind.Object)
            {
                efforts = await ReadEffortLevelsAsync(page, slider, raw.Str("status"), raw.Str("toggleLabel"));
                var now = SliderValue(slider, "now", 0);
                selectedThinkingId = now.ToString();
                selectedThinkingLabel = efforts.FirstOrDefault(o => o.Id == selectedThinkingId)?.Label
                    ?? EffortLabel(raw.Str("status"), raw.Str("toggleLabel"), now);
            }
        }
        finally { await CloseModelMenuAsync(page); }

        var models = new List<ModelOption>();
        var selectedModel = "";
        foreach (var item in raw.Items("models"))
        {
            if (item.Bool("disabled") || item.Bool("locked")) continue;
            var name = item.Str("name").Trim();
            if (name.Length == 0) continue;
            if (item.Bool("checked")) selectedModel = name;
            models.Add(new ModelOption(name, name, item.Str("sublabel").Trim(), ThinkingLevels: efforts));
        }
        return new ModelPickerState(models, selectedModel, selectedThinkingId, selectedThinkingLabel, "Thinking effort");
    }

    public async Task<ModelPickerState> SelectModelAsync(IPage page, string modelId, string thinkingId)
    {
        modelId = modelId.Trim();
        thinkingId = thinkingId.Trim();
        var menu = await OpenModelMenuAsync(page) ?? throw new InvalidOperationException("The model picker was not found");
        try
        {
            var raw = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
            if (raw.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("The model picker menu could not be read");
            var current = raw.Items("models").FirstOrDefault(item => item.Bool("checked")).Str("name").Trim();
            if (modelId.Length > 0 && !string.Equals(modelId, current, StringComparison.OrdinalIgnoreCase))
            {
                if (raw.Str("view") == "simple")
                {
                    var toggle = menu.Locator("[data-model-picker-view-toggle=\"true\"]").First;
                    if (await Dom.IsVisibleAsync(toggle)) { await toggle.ClickAsync(new() { Timeout = 3_000 }); await page.WaitForTimeoutAsync(300); }
                }
                if (!await page.EvaluateAsync<bool>(PageScripts.Get("chatgpt.mark_chatgpt_model_script"), modelId))
                    throw new InvalidOperationException($"Model not found: {modelId}");
                await menu.Locator("[data-live-gpt-model-target=\"1\"]").First.ClickAsync(new() { Timeout = 5_000 });
                await page.WaitForTimeoutAsync(400);
            }

            if (thinkingId.Length > 0)
            {
                menu = await OpenModelMenuAsync(page) ?? throw new InvalidOperationException("The model picker was not found");
                raw = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
                if (raw.Str("view") != "simple")
                {
                    await CloseModelMenuAsync(page);
                    raw = await OpenModelMenuAsync(page) is null ? default : await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
                }
                var slider = raw.Prop("slider");
                if (slider.ValueKind == JsonValueKind.Object)
                {
                    int min = SliderValue(slider, "min", 0), max = SliderValue(slider, "max", 0), now = SliderValue(slider, "now", min);
                    int? target = null;
                    if (int.TryParse(thinkingId, out var numeric)) target = Math.Clamp(numeric, min, max);
                    else
                    {
                        var efforts = await ReadEffortLevelsAsync(page, slider, raw.Str("status"), raw.Str("toggleLabel"));
                        var match = efforts.FirstOrDefault(o => string.Equals(o.Label, thinkingId, StringComparison.OrdinalIgnoreCase));
                        if (match is not null) target = int.Parse(match.Id);
                        var reread = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
                        if (reread.Prop("slider").ValueKind == JsonValueKind.Object) now = SliderValue(reread.Prop("slider"), "now", now);
                    }
                    if (target is null) throw new InvalidOperationException($"Thinking effort not found: {thinkingId}");
                    if (target != now)
                    {
                        await page.Locator("[data-reasoning-slider=\"true\"]").First.FocusAsync();
                        var direction = target > now ? "ArrowRight" : "ArrowLeft";
                        for (var i = 0; i <= Math.Abs(target.Value - now); i++)
                        {
                            var read = await page.EvaluateAsync<JsonElement>(ReadModelMenuScript);
                            var position = read.Prop("slider").ValueKind == JsonValueKind.Object ? SliderValue(read.Prop("slider"), "now", now) : now;
                            if (position == target) break;
                            await page.Keyboard.PressAsync(direction);
                            await page.WaitForTimeoutAsync(120);
                        }
                    }
                }
            }
        }
        finally { await CloseModelMenuAsync(page); }
        return await ListModelOptionsAsync(page);
    }

    // ------------------------------------------------------------------
    // Read aloud

    public async Task<bool> ClickReadAloudAsync(IPage page)
    {
        try
        {
            await page.EvaluateAsync(PageScripts.MediaTracker);
            var turns = page.Locator(AssistantTurnSelector);
            if (await turns.CountAsync() == 0)
            {
                Log.Warning("Read aloud found no assistant turn");
                return false;
            }
            var turn = turns.Last;
            var direct = turn.Locator(ReadAloudSelector);
            if (await direct.CountAsync() > 0 && await Dom.IsVisibleAsync(direct.Last))
            {
                await ClickActionControlAsync(page, direct.Last, "direct Read aloud");
            }
            else
            {
                var more = turn.Locator(MoreActionsSelector);
                if (await more.CountAsync() == 0 || !await Dom.IsVisibleAsync(more.Last))
                    throw new InvalidOperationException("The latest assistant turn has no visible More actions button");
                await ClickActionControlAsync(page, more.Last, "More actions", expandedControl: true);
                var item = page.Locator(ReadAloudMenuSelector).Last;
                await item.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
                await ClickActionControlAsync(page, item, "Read aloud menu item");
            }
            Log.Info("Clicked ChatGPT Read aloud");
            return true;
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException)
        {
            Log.Warning($"Unable to click ChatGPT Read aloud: {error.Message}");
            return false;
        }
    }

    private static async Task ClickActionControlAsync(IPage page, ILocator locator, string description, bool expandedControl = false)
    {
        try
        {
            await locator.ClickAsync(new() { Timeout = 3_000, Force = true });
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            if (expandedControl && await locator.GetAttributeAsync("aria-expanded") == "true") return;
            try
            {
                await page.WaitForTimeoutAsync(150);
                var media = await page.EvaluateAsync<JsonElement>(PageScripts.MediaProgress);
                if ((media.Num("playCount") ?? 0) > 0) return;
            }
            catch (PlaywrightException) { }
            Log.Debug($"Click failed for {description}; using a DOM click: {error.Message}");
            await locator.EvaluateAsync("element => element.click()");
        }
    }
}
