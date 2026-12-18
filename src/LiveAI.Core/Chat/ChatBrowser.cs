using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

/// <summary>LiveAI always runs its own browser profile, with one chat page.</summary>
public sealed record BrowserOptions(
    bool Headless,
    string DefaultProviderId,
    /// <summary>Playwright channels to try in order, e.g. "chrome", "msedge".</summary>
    IReadOnlyList<string> Channels,
    string OpeningPrompt,
    IReadOnlyDictionary<string, ModelChoice> Models,
    /// <summary>Copy the Python app's signed-in profile when LiveAI's own was never used.</summary>
    bool ImportLegacyProfile = false,
    string OpeningPromptName = "Opening prompt");

/// <summary>
/// Owns the browser connection and runs every page operation on one worker loop, as the
/// Python BrowserMonitor did. Requests are queued from any thread; results come back as
/// events raised on the worker, which the UI marshals to its own thread.
/// </summary>
public sealed partial class ChatBrowser : IChatBackend, IChatHistory, IModelPicker, IWebChatFeatures
{
    private const double ReplyTimeoutSeconds = 600;

    private readonly IReadOnlyDictionary<string, IChatProvider> _providers;
    private readonly ConcurrentQueue<Func<Task>> _requests = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private volatile BrowserOptions _options;
    private Task? _loop;

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private bool _headlessActive;
    private bool _forceVisible;
    private bool _reconnectRequested;
    private string _lastStatus = "";
    private IPage? _page;
    private ChatSession? _session;
    private IChatProvider? _openingProvider;
    private bool _sendOpeningPrompt;
    private bool _awaitingOpeningReply;
    private string? _openingMarker;
    private long? _openingCompleteSince;
    private long _nextLoginCheck;
    private long _readyDeadline;
    private bool _retriedHome;
    private IPage? _focusPage;
    private ICDPSession? _focusSession;

    private PendingSend? _pendingSend;
    private ActiveResponse? _activeResponse;
    private ActiveReading? _activeReading;
    private readonly Dictionary<string, string> _dictationInitialText = new();

    /// <summary>Decides per site whether replies are read by LiveAI's local voice.</summary>
    public Func<IChatProvider, bool> UsesLocalVoice { get; set; } = _ => false;

    public event Action<string>? StatusChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;            // success, text, message
    public event Action<string, string>? ResponseChanged;               // status, text
    public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    public event Action<bool, string>? ResponseFinished;
    public event Action<string, bool>? LocalVoiceUpdated;               // spoken text, final
    public event Action<string>? LocalVoiceAnnouncement;
    public event Action<string>? ReadingStarted;
    public event Action<string, double>? ReadingProgress;
    public event Action<bool, string>? ReadingFinished;
    public event Action<bool, string>? DictationStarted;
    public event Action<bool, string, string>? DictationFinished;       // success, text, message
    public event Action<bool, string>? ClearFinished;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;

    public ChatBrowser(BrowserOptions options, IReadOnlyDictionary<string, IChatProvider>? providers = null,
        string? promptHistoryPath = null)
    {
        _options = options;
        _providers = providers ?? ChatProviders.CreateAll();
        _promptHistory = new PromptHistory(promptHistoryPath ?? Path.Combine(AppPaths.ConfigDirectory, "chat-prompts.json"));
    }

    public IReadOnlyDictionary<string, IChatProvider> Providers => _providers;
    public string DisplayName(string providerId) => _providers[providerId].DisplayName;
    public Capability Capabilities(string providerId) => _providers.GetValueOrDefault(providerId)?.Capabilities ?? Capability.None;

    public void RequestSend(ChatRequest request) =>
        RequestSend(request.SessionId, request.Text, request.UseStagedAttachments ? null : request.Pictures.LastOrDefault(),
            request.UseStagedAttachments);

    public bool IsConnected => _context is not null;
    public bool IsHeadless => _headlessActive;

    public void Start()
    {
        _loop ??= Task.Run(RunAsync);
        _watchdog ??= new Timer(_ => ReportSlowStep(), null, 5_000, 5_000);
    }

    // The worker runs one Playwright call at a time; a call that never returns stalls every
    // chat operation, so name the step that is taking long in the log.
    private Timer? _watchdog;
    private volatile string _step = "idle";
    private long _stepSince = Environment.TickCount64;
    private string? _reportedStep;

    private void Step(string name)
    {
        _step = name;
        Interlocked.Exchange(ref _stepSince, Environment.TickCount64);
    }

    private void ReportSlowStep()
    {
        var step = _step;
        var seconds = (Environment.TickCount64 - Interlocked.Read(ref _stepSince)) / 1000;
        if (step == "idle" || seconds < 15 || _reportedStep == step + Interlocked.Read(ref _stepSince)) return;
        _reportedStep = step + Interlocked.Read(ref _stepSince);
        Log.Warning($"Browser worker has spent {seconds} s in: {step}");
    }

    /// <summary>Apply new options; the browser reconnects when hidden mode changed.</summary>
    public void Reconfigure(BrowserOptions options)
    {
        var reconnect = options.Headless != _options.Headless;
        _options = options;
        if (reconnect) { _forceVisible = false; RequestReconnect(); }
    }

    public void RequestReconnect()
    {
        _reconnectRequested = true;
        _wake.Release();
    }

    /// <summary>Open a visible window, e.g. so the user can sign in.</summary>
    public void Show()
    {
        Enqueue(async () =>
        {
            if (_headlessActive) { _forceVisible = true; _reconnectRequested = true; return; }
            if (_page is { IsClosed: false }) await _page.BringToFrontAsync();
        });
    }

    public void OpenChat(string providerId) => Enqueue(async () =>
    {
        if (_context is null || !_providers.TryGetValue(providerId, out var provider)) return;
        await OpenNewChatAsync(provider);
    });

    private void Enqueue(Func<Task> request)
    {
        _requests.Enqueue(request);
        _wake.Release();
    }

    // ------------------------------------------------------------------
    // Worker loop

    private async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (_reconnectRequested || (_context is null && !token.IsCancellationRequested))
                {
                    _reconnectRequested = false;
                    Step("connect");
                    await DisconnectAsync();
                    await ConnectAsync();
                }
                while (_requests.TryDequeue(out var request) && !token.IsCancellationRequested)
                {
                    Step("request");
                    try { await request(); }
                    catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException)
                    {
                        Log.Error("Browser request failed", error);
                    }
                }
                Step("open chat");
                if (!_reconnectRequested && Environment.TickCount64 >= _nextLoginCheck)
                {
                    _nextLoginCheck = Environment.TickCount64 + 1500;
                    await TrySendOpeningPromptAsync();
                }
                Step("send");
                await ProcessPendingSendAsync();
                Step("poll reply");
                await PollActiveResponseAsync();
                Step("poll Read aloud");
                await PollActiveReadingAsync();
            }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (PlaywrightException error)
            {
                Log.Warning($"Browser connection error: {error.Message}");
                if (_browser is { IsConnected: false }) await DisconnectAsync();
            }
            catch (Exception error)
            {
                Log.Error("Browser worker error", error);
            }

            Step("idle");
            var busy = _activeResponse is not null || _activeReading is not null || _pendingSend is not null;
            var delay = _context is null ? 3_000 : busy ? 250 : 750;
            try { await _wake.WaitAsync(delay, token); }
            catch (OperationCanceledException) { break; }
        }
        await DisconnectAsync();
    }

    private async Task ConnectAsync()
    {
        try
        {
            _playwright ??= await Playwright.CreateAsync();
            await LaunchPersistentAsync();
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or IOException)
        {
            Log.Warning($"Could not connect to the browser: {error.Message}");
            SetStatus($"Could not start the browser: {FirstLine(error.Message)}");
            ConnectionChanged?.Invoke(false);
            return;
        }
        if (_context is null) return;
        _context.Close += (_, _) => { _context = null; _wake.Release(); };
        ConnectionChanged?.Invoke(true);
        await OpenNewChatAsync(_providers.GetValueOrDefault(_options.DefaultProviderId) ?? _providers[ChatProviders.DefaultId]);
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    private async Task LaunchPersistentAsync()
    {
        var provider = _providers.GetValueOrDefault(_options.DefaultProviderId) ?? _providers[ChatProviders.DefaultId];
        var headless = _options.Headless && !_forceVisible && provider.Capabilities.HasFlag(Capability.Headless);
        var userData = AppPaths.BrowserProfileDirectory;
        if (_options.ImportLegacyProfile)
        {
            SetStatus("Importing sign-ins from Live GPT…");
            await Task.Run(() => BrowserProfileImport.ImportIfNew(AppPaths.LegacyBrowserProfileDirectory, userData));
        }
        Directory.CreateDirectory(userData);
        var args = new List<string> { "--disable-blink-features=AutomationControlled", "--hide-crash-restore-bubble" };
        Exception? last = null;
        foreach (var channel in _options.Channels.DefaultIfEmpty(null!))
        {
            try
            {
                SetStatus("Starting the browser…");
                _context = await _playwright!.Chromium.LaunchPersistentContextAsync(userData, new()
                {
                    Channel = channel,
                    Headless = headless,
                    Args = args,
                    IgnoreDefaultArgs = ["--enable-automation"],
                    ColorScheme = ColorScheme.Null,
                    ViewportSize = headless ? new ViewportSize { Width = 1280, Height = 900 } : ViewportSize.NoViewport,
                });
                _headlessActive = headless;
                Log.Info($"Launched {(channel ?? "chromium")} persistent profile headless={headless}");
                return;
            }
            catch (PlaywrightException error)
            {
                last = error;
                Log.Warning($"Could not launch {channel}: {FirstLine(error.Message)}");
            }
        }
        throw last ?? new InvalidOperationException("No browser channel is available");
    }

    private async Task OpenNewChatAsync(IChatProvider provider)
    {
        if (_context is null) return;
        var page = _page is { IsClosed: false } ? _page :
            _context.Pages.FirstOrDefault(p => !p.IsClosed && (ChatProviders.IsSupported(p.Url)
                || p.Url is "about:blank" or "chrome://newtab/" or "edge://newtab/")) ?? await _context.NewPageAsync();
        await BeginChatAsync(page, provider);
    }

    internal async Task BeginChatAsync(IPage page, IChatProvider provider, ChatProject? project = null, bool sendPrompt = true)
    {
        ResetChat(page);
        _openingProject = project;
        _sendOpeningPrompt = sendPrompt;
        _retriedHome = false;
        await NavigateHomeAsync(page, provider);
    }

    private void ResetChat(IPage page)
    {
        _page = page;
        _session = null;
        _openingProvider = null;
        _openingProject = null;
        _openingMarker = null;
        _pendingPromptRecord = null;
        _awaitingOpeningReply = false;
        _openingCompleteSince = null;
        _pendingSend = null;
        _activeResponse = null;
        _activeReading = null;
        _dictationInitialText.Clear();
        SessionChanged?.Invoke(null);
    }

    private async Task NavigateHomeAsync(IPage page, IChatProvider provider)
    {
        _openingProvider = null;
        SetStatus("Starting a new chat…");
        try
        {
            // Always navigate, even if Chromium restored a supported conversation.
            await page.GotoAsync(_openingProject?.Id ?? provider.HomeUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            await SyncFocusEmulationAsync();
            _openingProvider = provider;
            _nextLoginCheck = 0;
            _readyDeadline = Environment.TickCount64 + 30_000;
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            Log.Warning($"Could not open {provider.DisplayName}: {FirstLine(error.Message)}");
            OpeningFailed?.Invoke("Could not open the chat. Try New chat again.");
        }
    }

    private bool IsOpeningTarget(IChatProvider provider, string url) =>
        provider.IsNewChatUrl(url) && (_openingProject == null ? !ChatProviders.IsProjectUrl(url)
            : new Uri(url).GetLeftPart(UriPartial.Path).TrimEnd('/') == _openingProject.Id);

    // Poll on the worker so sign-in can take as long as needed and Show browser still works.
    // Do not expose a session to hotkeys, dictation or screenshots until the site accepts the prompt.
    internal async Task TrySendOpeningPromptAsync()
    {
        if (_page is not { IsClosed: false } page)
        {
            if (_session is not null || _openingProvider is not null)
            {
                _session = null;
                _openingProvider = null;
                SessionChanged?.Invoke(null);
                OpeningFailed?.Invoke("The chat tab was closed");
            }
            return;
        }
        if (_openingProvider is not { } provider)
        {
            await RememberNewChatAsync(page);
            return;
        }
        var signedIn = await provider.IsLoggedInAsync(page);
        if (signedIn == false || (signedIn is null && !provider.MatchesUrl(page.Url)))
        {
            SetStatus("Sign in to the chat site in the browser window");
            _readyDeadline = Environment.TickCount64 + 30_000;
            if (_headlessActive) { _forceVisible = true; _reconnectRequested = true; }
            return;
        }
        // Sign-in can redirect back to a conversation. Never type into it.
        if (signedIn == true && !IsOpeningTarget(provider, page.Url) && !_retriedHome)
        {
            _retriedHome = true;
            await NavigateHomeAsync(page, provider);
            return;
        }
        if (signedIn != true || !IsOpeningTarget(provider, page.Url) || !await provider.IsNewChatReadyAsync(page))
        {
            if (Environment.TickCount64 < _readyDeadline) return;
            _openingProvider = null;
            OpeningFailed?.Invoke("Could not open the chat. Try New chat again.");
            return;
        }

        // A timeout after clicking Send is ambiguous. Never submit a second copy automatically.
        _openingProvider = null;
        var options = _sendOpeningPrompt ? _options : _options with { OpeningPrompt = "" };
        await FinishOpeningAsync(page, provider, options, project: _openingProject);
    }

    private async Task FinishOpeningAsync(IPage page, IChatProvider provider, BrowserOptions options,
        string? recentKey = null, IReadOnlyList<ChatMessage>? history = null, string? title = null, ChatProject? project = null)
    {
        // Read the picker before sending. Opening menus during generation can interrupt
        // the composer, and saved models may no longer be offered by the site.
        var models = ModelPickerState.Empty;
        try
        {
            models = await provider.ListModelOptionsAsync(page);
            if (options.Models.TryGetValue(provider.Id, out var saved) && saved is { ModelId.Length: > 0 }
                && models.Models.FirstOrDefault(m => m.Id == saved.ModelId) is { } choice)
            {
                var thinking = choice.Levels.Any(l => l.Id == saved.ThinkingId) ? saved.ThinkingId : "";
                if (models.SelectedModelId != saved.ModelId || (thinking.Length > 0 && thinking != models.SelectedThinkingId))
                    models = await provider.SelectModelAsync(page, saved.ModelId, thinking);
            }
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException)
        {
            Log.Warning($"Could not restore the model: {FirstLine(error.Message)}");
        }
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            var hasPrompt = !string.IsNullOrWhiteSpace(options.OpeningPrompt);
            var alreadySent = false;
            if (recentKey is null)
            {
                if (!IsOpeningTarget(provider, page.Url) || !await provider.IsNewChatReadyAsync(page)) throw new InvalidOperationException("Chat changed during setup");
            }
            else
            {
                // Older turns may have arrived while the model picker was open.
                var latest = await ReadHistoryAsync(page, provider.Id, full: false);
                if (!latest.Where(m => m.IsUser).SequenceEqual(history!.Where(m => m.IsUser)))
                    history = await WaitForHistoryAsync(page, provider, recentKey);
                if (ChatProviders.ConversationKey(provider.Id, page.Url) != recentKey)
                    throw new InvalidOperationException("Chat changed during setup");
                alreadySent = _promptHistory.Contains(recentKey, options.OpeningPrompt)
                    || PromptHistory.Matches(history!, options.OpeningPrompt);
            }

            if (hasPrompt && !alreadySent)
            {
                SetStatus("Sending the opening prompt…");
                _openingMarker = await provider.TurnMarkerAsync(page);
                await provider.SendAsync(page, options.OpeningPrompt, null, preserveAttachments: false, _stop.Token);
                _awaitingOpeningReply = true;
            }

            if (hasPrompt)
            {
                var key = recentKey ?? ChatProviders.ConversationKey(provider.Id, page.Url);
                if (key is not null) _promptHistory.Remember(key, options.OpeningPrompt, options.OpeningPromptName);
                // A new chat may get its URL after Send returns.
                else _pendingPromptRecord = (options.OpeningPrompt, options.OpeningPromptName, Environment.TickCount64 + 60_000);
            }

            _session = new ChatSession(Guid.NewGuid().ToString("N"), provider.Id,
                history is null ? null : _promptHistory.VisibleHistory(recentKey!, history), Title: title, Project: project);
            SessionChanged?.Invoke(_session);
            ModelStateChanged?.Invoke(_session.Id, models);
            SetStatus(_headlessActive ? "Connected (hidden browser)" : "Connected");
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException or UsageLimitException)
        {
            Log.Warning($"Could not send the opening prompt: {FirstLine(error.Message)}");
            OpeningFailed?.Invoke(error is UsageLimitException ? error.Message : "Could not send the opening prompt. Try New chat again.");
        }
    }

    private async Task DisconnectAsync()
    {
        await ClearFocusEmulationAsync();
        var hadConnection = _context is not null || _browser is not null;
        if (_activeResponse is not null) { ResponseFinished?.Invoke(false, "Browser disconnected"); _activeResponse = null; }
        if (_activeReading is not null) { ReadingFinished?.Invoke(false, "Browser disconnected"); _activeReading = null; }
        if (_pendingSend is not null) { SendFinished?.Invoke(false, _pendingSend.Text, "Browser is not connected"); _pendingSend = null; }
        try
        {
            if (_browser is not null) await _browser.CloseAsync();
            else if (_context is not null) await _context.CloseAsync();
        }
        catch (PlaywrightException) { }
        _browser = null;
        _context = null;
        _headlessActive = false;
        if (hadConnection)
        {
            ConnectionChanged?.Invoke(false);
            SetStatus("Browser disconnected");
        }
        _page = null;
        _openingProvider = null;
        _pendingPromptRecord = null;
        if (_session is not null)
        {
            _session = null;
            SessionChanged?.Invoke(null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _watchdog?.Dispose();
        _wake.Release();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { Log.Warning("Browser worker did not stop in time"); }
        }
        _playwright?.Dispose();
        _playwright = null;
    }

    // ------------------------------------------------------------------
    // Each chat gets a new id, even when the same browser page is reused.
    private IPage? FindPage(string tabId) =>
        _session is { } session && session.Id == tabId && _page is { IsClosed: false } page
        && _providers[session.ProviderId].MatchesUrl(page.Url) ? page : null;

    private IChatProvider ProviderFor(IPage page) =>
        _providers.GetValueOrDefault(ChatProviders.IdForUrl(page.Url) ?? "") ?? _providers[ChatProviders.DefaultId];

    /// <summary>Chromium throttles hidden tabs; make the selected chat behave as focused.</summary>
    private async Task SyncFocusEmulationAsync()
    {
        var page = _page;
        if (page == _focusPage) return;
        await ClearFocusEmulationAsync();
        if (page is null) return;
        _focusPage = page;
        try
        {
            _focusSession = await page.Context.NewCDPSessionAsync(page);
            await _focusSession.SendAsync("Emulation.setFocusEmulationEnabled", new Dictionary<string, object> { ["enabled"] = true });
        }
        catch (PlaywrightException error)
        {
            Log.Warning($"Could not enable background focus for the chat tab: {error.Message}");
        }
    }

    private async Task ClearFocusEmulationAsync()
    {
        var session = _focusSession;
        _focusSession = null;
        _focusPage = null;
        if (session is null) return;
        try
        {
            await session.SendAsync("Emulation.setFocusEmulationEnabled", new Dictionary<string, object> { ["enabled"] = false });
            await session.DetachAsync();
        }
        catch (PlaywrightException) { }
    }

    private void SetStatus(string status)
    {
        if (status == _lastStatus) return;
        _lastStatus = status;
        StatusChanged?.Invoke(status);
    }

    // ------------------------------------------------------------------
    // Requests: composer and models

    public void RequestClear(string tabId) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) { ClearFinished?.Invoke(false, "The chat is no longer available"); return; }
        try { await ProviderFor(page).ClearComposerAsync(page); ClearFinished?.Invoke(true, "Text cleared"); }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            ClearFinished?.Invoke(false, $"Could not clear the input: {error.Message}");
        }
    });

    public void RequestModelOptions(string tabId) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) return;
        try { ModelStateChanged?.Invoke(tabId, await ProviderFor(page).ListModelOptionsAsync(page)); }
        catch (PlaywrightException error) { Log.Warning($"Could not read model options: {error.Message}"); }
    });

    public void RequestSelectModel(string tabId, string modelId, string thinkingId) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) { ModelSelected?.Invoke(false, "The chat is no longer available"); return; }
        try
        {
            var state = await ProviderFor(page).SelectModelAsync(page, modelId, thinkingId);
            ModelStateChanged?.Invoke(tabId, state);
            ModelSelected?.Invoke(true, modelId);
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException)
        {
            Log.Error("Unable to switch the model or thinking level", error);
            ModelSelected?.Invoke(false, $"Could not switch model: {error.Message}");
        }
    });

    // ------------------------------------------------------------------
    // Screenshots added before sending

    public void RequestAddScreenshot(string tabId, byte[] webp) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) return;
        var provider = ProviderFor(page);
        if (!provider.Capabilities.HasFlag(Capability.ImageUpload)) return;
        try
        {
            // Retrying would clear the screenshots added earlier.
            await provider.PasteScreenshotAsync(page, webp);
            await provider.UploadScreenshotAsync(page, webp, preserve: true, attempts: 1);
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException)
        {
            Log.Error("Unable to add the screenshot", error);
        }
    });

    public void RequestClearAttachments(string tabId) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) return;
        try { await ProviderFor(page).ClearAttachmentsAsync(page); }
        catch (PlaywrightException error) { Log.Warning($"Could not remove screenshots: {error.Message}"); }
    });

    /// <summary>Remove one added screenshot, counted from the last one added (0 is the last).</summary>
    public void RequestRemoveAttachment(string tabId, int fromEnd) => Enqueue(async () =>
    {
        var page = FindPage(tabId);
        if (page is null) return;
        try { await ProviderFor(page).RemoveAttachmentAsync(page, fromEnd); }
        catch (PlaywrightException error) { Log.Warning($"Could not remove the screenshot: {error.Message}"); }
    });

    // ------------------------------------------------------------------
    // Dictation

    /// <summary>Start the site's dictation. Cancel the returned token source to abandon the start.</summary>
    public CancellationTokenSource RequestStartDictation(string tabId, byte[]? screenshotWebp)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Enqueue(() => StartDictationAsync(tabId, screenshotWebp, cancel.Token));
        return cancel;
    }

    private async Task StartDictationAsync(string tabId, byte[]? screenshotWebp, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) { DictationFinished?.Invoke(true, "", "Dictation cancelled"); return; }
        var page = FindPage(tabId);
        if (page is null) { DictationStarted?.Invoke(false, "The chat is no longer available"); return; }
        var provider = ProviderFor(page);
        if (!provider.Capabilities.HasFlag(Capability.Dictation))
        {
            DictationStarted?.Invoke(false, "Browser dictation is not available on this site");
            return;
        }
        var initial = "";
        var started = false;
        var pasted = false;
        try
        {
            await provider.CancelExistingDictationAsync(page, ct);
            initial = await provider.ReadComposerTextAsync(page);
            if (screenshotWebp is not null && provider.Capabilities.HasFlag(Capability.ImageUpload))
            {
                await provider.ClearAttachmentsAsync(page);
                pasted = true;
                await provider.PasteScreenshotAsync(page, screenshotWebp);
                await provider.WaitForScreenshotAttachmentAsync(page, ct);
            }
            ct.ThrowIfCancellationRequested();
            started = true;
            await provider.StartDictationAsync(page, ct);
            ct.ThrowIfCancellationRequested();
            _dictationInitialText[tabId] = initial;
            DictationStarted?.Invoke(true, "Browser dictation is listening");
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!_stop.IsCancellationRequested)
                {
                    if (started && await provider.CancelExistingDictationAsync(page, CancellationToken.None))
                        await provider.SetComposerTextAsync(page, initial);
                    if (pasted) await provider.ClearAttachmentsAsync(page);
                }
                DictationFinished?.Invoke(true, initial, "Dictation cancelled");
            }
            catch (Exception error) when (error is PlaywrightException or InvalidOperationException)
            {
                DictationStarted?.Invoke(false, $"Could not cancel browser dictation: {error.Message}");
            }
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException or UsageLimitException)
        {
            Log.Error("Unable to start browser dictation", error);
            if (started) await ResetDictationAsync(provider, page, initial);
            DictationStarted?.Invoke(false, $"Could not start browser dictation: {error.Message}");
        }
    }

    public void RequestFinishDictation(string tabId) => Enqueue(() => EndDictationAsync(tabId, cancel: false));
    public void RequestCancelDictation(string tabId) => Enqueue(() => EndDictationAsync(tabId, cancel: true));

    private async Task EndDictationAsync(string tabId, bool cancel)
    {
        var page = FindPage(tabId);
        if (page is null) { DictationFinished?.Invoke(false, "", "The chat is no longer available"); return; }
        var provider = ProviderFor(page);
        _dictationInitialText.Remove(tabId, out var initial);
        initial ??= "";
        try
        {
            var text = cancel
                ? await provider.CancelDictationAsync(page, initial, _stop.Token)
                : await provider.FinishDictationAsync(page, initial, _stop.Token);
            DictationFinished?.Invoke(true, text, cancel ? "Dictation cancelled" : "Dictation copied");
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException)
        {
            Log.Error($"Unable to {(cancel ? "cancel" : "finish")} browser dictation", error);
            await ResetDictationAsync(provider, page, initial);
            DictationFinished?.Invoke(false, "", $"Could not {(cancel ? "cancel" : "finish")} browser dictation: {error.Message}");
        }
    }

    private async Task ResetDictationAsync(IChatProvider provider, IPage page, string initial)
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            if (await provider.CancelExistingDictationAsync(page, CancellationToken.None))
                await provider.SetComposerTextAsync(page, initial);
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException)
        {
            Log.Warning($"Could not reset browser dictation after a failure: {error.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Sending and replies

    private sealed class PendingSend(string tabId, string text, byte[]? screenshot, bool preserveAttachments)
    {
        public string TabId { get; } = tabId;
        public string Text { get; } = text;
        public byte[]? Screenshot { get; } = screenshot;
        public bool PreserveAttachments { get; } = preserveAttachments;
        public long StartedAt { get; } = Environment.TickCount64;
        public long? StopClickedAt { get; set; }
        public bool WaitingNotified { get; set; }
    }

    private sealed class ActiveResponse(IPage page, string? turnMarkerBefore)
    {
        public IPage Page { get; } = page;
        public string? TurnMarkerBefore { get; } = turnMarkerBefore;
        public long StartedAt { get; } = Environment.TickCount64;
        public string LastText { get; set; } = "";
        public string LastHtml { get; set; } = "";
        public string LastStatus { get; set; } = "";
        public IReadOnlyList<ReplyLink> LastLinks { get; set; } = [];
        public string LastSpokenText { get; set; } = "";
        public long LastTextChangedAt { get; set; } = Environment.TickCount64;
        public long? CompletionCandidateAt { get; set; }
    }

    private sealed class ActiveReading(IPage page, string fullText)
    {
        public IPage Page { get; } = page;
        public string FullText { get; } = fullText;
        public long StartedAt { get; } = Environment.TickCount64;
        public bool AudioSeen { get; set; }
        public long? PlaybackStartedAt { get; set; }
        public int LastPlayCount { get; set; }
        public long? QuietSince { get; set; }
        public double LastMediaTime { get; set; }
        public double CompletedMediaTime { get; set; }
        public double? LastFraction { get; set; }
    }

    /// <summary>Send a prompt. A newer send replaces one still waiting.</summary>
    public void RequestSend(string tabId, string text, byte[]? screenshotWebp, bool preserveAttachments) => Enqueue(() =>
    {
        if (_pendingSend is not null) Log.Info("Replaced a queued send with a newer message");
        _pendingSend = new PendingSend(tabId, text, screenshotWebp, preserveAttachments);
        return Task.CompletedTask;
    });

    /// <summary>Stop the reply being written or read aloud.</summary>
    public void RequestStopReply() => Enqueue(async () =>
    {
        var pending = _pendingSend;
        _pendingSend = null;
        var response = _activeResponse;
        var reading = _activeReading;
        _activeResponse = null;
        _activeReading = null;
        if (response is not null)
        {
            try { await ProviderFor(response.Page).StopGeneratingAsync(response.Page); }
            finally { ResponseFinished?.Invoke(false, "Stopped"); }
        }
        else if (pending != null) SendFinished?.Invoke(false, pending.Text, "Stopped");
        if (reading is not null)
        {
            try { await reading.Page.EvaluateAsync(PageScripts.MediaStop); } catch (PlaywrightException) { }
            ReadingFinished?.Invoke(false, "Stopped");
        }
    });

    /// <summary>Stop the site's Read aloud only, leaving a reply that is still being written.</summary>
    public void RequestStopReading() => Enqueue(async () =>
    {
        var reading = _activeReading;
        _activeReading = null;
        if (reading is null) return;
        try { await reading.Page.EvaluateAsync(PageScripts.MediaStop); } catch (PlaywrightException) { }
        ReadingFinished?.Invoke(false, "Stopped");
    });

    private async Task ProcessPendingSendAsync()
    {
        var pending = _pendingSend;
        if (pending is null) return;
        if (_context is null) { _pendingSend = null; SendFinished?.Invoke(false, pending.Text, "Browser is not connected"); return; }
        if (_activeReading is not null)
        {
            // A new message interrupts Read aloud.
            try { await _activeReading.Page.EvaluateAsync(PageScripts.MediaStop); } catch (PlaywrightException) { }
            ReadingFinished?.Invoke(false, "Stopped for a new message");
            _activeReading = null;
        }
        var page = FindPage(pending.TabId);
        if (page is null) { _pendingSend = null; SendFinished?.Invoke(false, pending.Text, "The chat is no longer available"); return; }
        var provider = ProviderFor(page);
        Step("send: usage limit check");
        var usage = await provider.UsageLimitMessageAsync(page);
        if (usage.Length > 0) { _pendingSend = null; SendFinished?.Invoke(false, pending.Text, usage); return; }
        Step("send: dismiss popups");
        await provider.DismissBlockingPopupAsync(page);
        // Interrupting the first turn can discard the opening prompt. Keep the user's
        // first question queued until the site has finished the opening exchange.
        if (_awaitingOpeningReply)
        {
            Step("send: wait for the opening reply");
            var opening = await provider.ResponseSnapshotAsync(page, _openingMarker);
            if (opening.ErrorMessage is { } error)
            {
                _pendingSend = null;
                SendFinished?.Invoke(false, pending.Text, error);
                return;
            }
            // Gemini can render the reply actions before the composer accepts another message.
            var now = Environment.TickCount64;
            if (opening.HasNewTurn && !opening.IsGenerating && opening.HasCompletionControls)
                _openingCompleteSince ??= now;
            else _openingCompleteSince = null;
            if (_openingCompleteSince is null || now - _openingCompleteSince < 1_000)
            {
                if (Environment.TickCount64 - pending.StartedAt >= ReplyTimeoutSeconds * 1000)
                {
                    _pendingSend = null;
                    SendFinished?.Invoke(false, pending.Text, "Timed out waiting for the previous reply to finish");
                }
                else if (!pending.WaitingNotified)
                {
                    pending.WaitingNotified = true;
                    ResponseChanged?.Invoke("Waiting for the opening reply…", "");
                }
                return;
            }
            _awaitingOpeningReply = false;
        }
        _activeResponse = null; // A new prompt supersedes tracking of the prior reply.

        Step("send: check for a reply in progress");
        if (await provider.IsGeneratingAsync(page))
        {
            // Interrupt the reply still being written; click again if the site ignored it.
            var now = Environment.TickCount64;
            if (pending.StopClickedAt is null || now - pending.StopClickedAt >= 3_000)
            {
                pending.StopClickedAt = now;
                if (await provider.StopGeneratingAsync(page)) Log.Info($"Stopped the {provider.DisplayName} reply to send a new message");
                if (!await provider.IsGeneratingAsync(page)) goto send;
            }
            if (now - pending.StartedAt >= ReplyTimeoutSeconds * 1000)
            {
                _pendingSend = null;
                SendFinished?.Invoke(false, pending.Text, "Timed out waiting for the previous reply to finish");
                return;
            }
            if (!pending.WaitingNotified)
            {
                pending.WaitingNotified = true;
                ResponseChanged?.Invoke("Stopping the previous reply…", "");
            }
            return;
        }

    send:
        _pendingSend = null;
        var screenshot = pending.Screenshot;
        var sentMessage = "Sent";
        if (screenshot is not null && !provider.Capabilities.HasFlag(Capability.ImageUpload))
        {
            screenshot = null;
            sentMessage = "Sent without the screenshot";
        }
        string? markerBefore;
        try
        {
            Step("send: read the last turn");
            markerBefore = await provider.TurnMarkerAsync(page);
            Step("send: type and submit");
            await provider.SendAsync(page, pending.Text, screenshot, pending.PreserveAttachments, _stop.Token);
        }
        catch (UsageLimitException error)
        {
            SendFinished?.Invoke(false, pending.Text, error.Message);
            return;
        }
        catch (Exception error) when (error is PlaywrightException or InvalidOperationException or TimeoutException)
        {
            if (await provider.IsGeneratingAsync(page) && Environment.TickCount64 - pending.StartedAt < ReplyTimeoutSeconds * 1000)
            {
                _pendingSend ??= pending;
                return;
            }
            Log.Error($"Unable to send text to chat url={page.Url} headless={_headlessActive}", error);
            // A signed-out page has a different message box, so the send times out; say why.
            var loggedIn = await provider.IsLoggedInAsync(page);
            if (loggedIn == false || _headlessActive && loggedIn != true)
            {
                if (_headlessActive) { _forceVisible = true; _reconnectRequested = true; }
                SendFinished?.Invoke(false, pending.Text, $"Sign in to {provider.DisplayName} in the browser window");
                return;
            }
            SendFinished?.Invoke(false, pending.Text, $"Could not send: {FirstLine(error.Message)}");
            return;
        }
        Log.Info($"Sent text to chat characters={pending.Text.Length}");
        _activeResponse = new ActiveResponse(page, markerBefore);
        SendFinished?.Invoke(true, pending.Text, sentMessage);
    }

    private void FailResponse(string message)
    {
        var response = _activeResponse;
        _activeResponse = null;
        if (response is not null && UsesLocalVoice(ProviderFor(response.Page)))
        {
            LocalVoiceAnnouncement?.Invoke(message);
            if (response.LastSpokenText.Length > 0) LocalVoiceUpdated?.Invoke(response.LastSpokenText, true);
        }
        ResponseFinished?.Invoke(false, message);
    }

    private async Task PollActiveResponseAsync()
    {
        var response = _activeResponse;
        if (response is null) return;
        var now = Environment.TickCount64;
        // The deadline holds even when every read fails or the turn stays unmounted.
        if (now - response.StartedAt >= ReplyTimeoutSeconds * 1000) { FailResponse("Timed out while waiting for a reply"); return; }
        var provider = ProviderFor(response.Page);
        await provider.DismissBlockingPopupAsync(response.Page);
        ResponseSnapshot snapshot;
        try { snapshot = await provider.ResponseSnapshotAsync(response.Page, response.TurnMarkerBefore); }
        catch (PlaywrightTimeoutException)
        {
            // Sites can replace the turn between locator calls; retry next poll.
            response.CompletionCandidateAt = null;
            return;
        }
        catch (PlaywrightException error)
        {
            if (response.Page.IsClosed) { FailResponse("The chat tab was closed"); return; }
            Log.Error("Unable to read the chat response", error);
            FailResponse($"Could not read the reply: {FirstLine(error.Message)}");
            return;
        }
        if (_activeResponse != response) return;
        if (snapshot.ErrorMessage is not null) { FailResponse(snapshot.ErrorMessage); return; }

        if (!snapshot.HasNewTurn)
        {
            response.CompletionCandidateAt = null;
            if (snapshot.Status != response.LastStatus && (snapshot.IsGenerating || provider.IsThinkingStatus(response.LastStatus)))
            {
                response.LastStatus = snapshot.Status;
                ResponseChanged?.Invoke(snapshot.Status, response.LastText);
            }
            return;
        }

        var textChanged = snapshot.Text != response.LastText;
        var htmlChanged = snapshot.Html != response.LastHtml;
        var linksChanged = !snapshot.LinkList.SequenceEqual(response.LastLinks);
        if (linksChanged) response.LastLinks = snapshot.LinkList;
        if (htmlChanged)
        {
            response.LastHtml = snapshot.Html;
            if (snapshot.Text.Length == 0) { response.LastTextChangedAt = now; response.CompletionCandidateAt = null; }
        }
        if (textChanged)
        {
            response.LastText = snapshot.Text;
            response.LastTextChangedAt = now;
            response.CompletionCandidateAt = null;
        }
        if (textChanged || snapshot.Status != response.LastStatus)
        {
            response.LastStatus = snapshot.Status;
            ResponseChanged?.Invoke(snapshot.Status, snapshot.Text);
        }
        if (htmlChanged || linksChanged) ResponseHtmlChanged?.Invoke(snapshot.Html, snapshot.LinkList);

        var local = UsesLocalVoice(provider);
        var spoken = snapshot.SpokenText;
        if (spoken.Length > 0) response.LastSpokenText = spoken;
        if (textChanged && local && spoken.Length > 0) LocalVoiceUpdated?.Invoke(spoken, false);

        var candidate = (snapshot.Text.Length > 0 || snapshot.Html.Contains("<img "))
                        && !snapshot.IsGenerating && snapshot.HasCompletionControls;
        if (candidate) response.CompletionCandidateAt ??= now;
        else response.CompletionCandidateAt = null;
        var complete = candidate
                       && now - response.LastTextChangedAt >= 2_000
                       && now - response.CompletionCandidateAt >= 2_000
                       && now - response.StartedAt >= 2_000;
        if (!complete) return;

        _activeResponse = null;
        if (_session is { } active)
        {
            try
            {
                var title = (await response.Page.TitleAsync()).Trim();
                if (title.Length > 0 && title is not ("ChatGPT" or "Gemini" or "Google Gemini"))
                    ConversationTitleChanged?.Invoke(active.Id, title);
            }
            catch (PlaywrightException) { /* The reply is complete even if the title changed during navigation. */ }
        }
        if (snapshot.Text.Length == 0) { ResponseFinished?.Invoke(true, "Reply complete"); return; }
        if (local)
        {
            if (spoken.Length == 0)
            {
                // Nothing but code: show it, read nothing.
                LocalVoiceUpdated?.Invoke("", true);
                ResponseFinished?.Invoke(true, "Reply complete");
                return;
            }
            Log.Info($"Reply is stable; handing it to local voice characters={spoken.Length}");
            LocalVoiceUpdated?.Invoke(spoken, true);
            ResponseFinished?.Invoke(true, "Reply complete · Local voice queued");
            return;
        }
        if (provider.Capabilities.HasFlag(Capability.ReadAloud) && await provider.ClickReadAloudAsync(response.Page))
        {
            _activeReading = new ActiveReading(response.Page, snapshot.Text);
            ReadingStarted?.Invoke("Preparing Read aloud…");
            ReadingProgress?.Invoke(snapshot.Text, 0);
            ResponseFinished?.Invoke(true, "Reply complete");
        }
        else
        {
            ResponseFinished?.Invoke(true, provider.Capabilities.HasFlag(Capability.ReadAloud)
                ? "Reply complete · Read aloud was unavailable"
                : "Reply complete");
        }
    }

    private async Task PollActiveReadingAsync()
    {
        var reading = _activeReading;
        if (reading is null) return;
        var now = Environment.TickCount64;
        var sinceClick = (now - reading.StartedAt) / 1000.0;
        var estimated = EstimatedReadingSeconds(reading.FullText);
        JsonElement media = default;
        try { media = await reading.Page.EvaluateAsync<JsonElement>(PageScripts.MediaProgress); }
        catch (PlaywrightException error) { Log.Warning($"Unable to read playback progress: {error.Message}"); }

        double? fraction = null;
        var finished = false;
        if (media.ValueKind == JsonValueKind.Object)
        {
            var playCount = (int)(media.Num("playCount") ?? 0);
            var currentTime = media.Num("currentTime") ?? 0;
            var duration = media.Num("duration");
            var paused = media.Bool("paused");
            var ended = media.Bool("ended");
            if (playCount > 0 && (currentTime > 0.02 || !paused))
            {
                reading.AudioSeen = true;
                reading.PlaybackStartedAt ??= now;
            }
            if (playCount != reading.LastPlayCount) { reading.LastPlayCount = playCount; reading.QuietSince = null; }
            if (reading.PlaybackStartedAt is not null)
            {
                var elapsed = media.Num("playedTime");
                if (elapsed is null)
                {
                    if (currentTime < reading.LastMediaTime - 0.05) reading.CompletedMediaTime += reading.LastMediaTime;
                    reading.LastMediaTime = currentTime;
                    elapsed = reading.CompletedMediaTime + currentTime;
                }
                var durationIsFinal = media.Prop("durationIsFinal").ValueKind != JsonValueKind.False;
                var whole = duration is not null && durationIsFinal && (int)(media.Num("mediaCount") ?? 1) == 1
                            && reading.CompletedMediaTime == 0 && duration >= estimated * 0.35;
                fraction = whole ? Math.Clamp(currentTime / duration!.Value, 0, 1) : Math.Min(elapsed.Value / estimated, 0.99);
            }
            if (reading.AudioSeen && !paused && !ended) reading.QuietSince = null;
            else if (reading.AudioSeen && ended)
            {
                reading.QuietSince ??= now;
                finished = now - reading.QuietSince >= 4_000;
                if (finished) fraction = 1;
            }
            else reading.QuietSince = null; // Paused or stalled audio is still a reading session.
        }
        else if (reading.AudioSeen)
        {
            fraction = reading.LastFraction;
            reading.QuietSince ??= now;
            finished = now - reading.QuietSince >= 4_000;
        }
        if (!reading.AudioSeen && sinceClick >= 8)
        {
            reading.PlaybackStartedAt ??= now;
            var elapsed = (now - reading.PlaybackStartedAt.Value) / 1000.0;
            fraction = Math.Min(elapsed / estimated, 1);
            finished = elapsed >= estimated;
        }
        if (fraction is null) return;
        if (reading.LastFraction is null || Math.Abs(fraction.Value - reading.LastFraction.Value) >= 0.0001)
        {
            reading.LastFraction = fraction;
            ReadingProgress?.Invoke(reading.FullText, fraction.Value);
        }
        if (!finished) return;
        Log.Info($"Read aloud finished media_detected={reading.AudioSeen}");
        _activeReading = null;
        ReadingFinished?.Invoke(true, "Read aloud complete");
    }

    [GeneratedRegex(@"[㐀-鿿豈-﫿぀-ヿ가-힯]")]
    private static partial Regex CjkCharacter();
    [GeneratedRegex(@"[^\W_]+(?:['’][^\W_]+)*")]
    private static partial Regex Word();
    [GeneratedRegex(@"[.!?。！？;；\n]")]
    private static partial Regex LongPause();
    [GeneratedRegex(@"[,，、:：]")]
    private static partial Regex ShortPause();

    /// <summary>Rough speech duration; CJK is counted per character, not per space-separated word.</summary>
    internal static double EstimatedReadingSeconds(string text)
    {
        var characters = CjkCharacter().Matches(text).Count;
        var words = Word().Matches(CjkCharacter().Replace(text, " ")).Count;
        var pauses = LongPause().Matches(text).Count * 0.3 + ShortPause().Matches(text).Count * 0.12;
        return Math.Max(words / 1.9 + characters / 3.5 + pauses, 2.0);
    }
}
