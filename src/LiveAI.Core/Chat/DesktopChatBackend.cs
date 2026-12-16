using System.Threading.Channels;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Attaches to the open desktop chat. Only explicit conversation navigation can send an opening prompt.</summary>
public sealed partial class DesktopChatBackend(IDesktopChatWindow window) : IChatBackend, IChatHistory, IModelPicker, IChatDictation
{
    public const string Id = "codex-desktop";
    private const string Unavailable = "Open a chat in Codex Desktop and reconnect.";
    private const string Changed = "The desktop chat changed. Check the active conversation before retrying.";
    private const string NeedsInput = "Respond to the pending question in Codex Desktop.";
    private const string ImageError = "Check the image attachments in Codex Desktop. Nothing was sent.";
    private const string Busy = "Finish the current desktop reply first.";
    private const string Draft = "Clear the desktop draft and attachments before sending.";
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private Task? _worker;
    private CancellationTokenSource? _turn;
    private volatile string? _sessionId;
    private DesktopChatPage? _target;
    private bool _followWindow;
    private int _checkingWindow;
    public ChatPrompt? OpeningPrompt { get; set; }
    private readonly PromptHistory _promptHistory = new(Path.Combine(AppPaths.ConfigDirectory, "desktop-prompts.json"));

    public event Action<string>? StatusChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;
    public event Action<string, string>? ResponseChanged;
    public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    public event Action<bool, string>? ResponseFinished;
    public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;

    public sealed record ConnectionState(bool Connected, bool Connecting, string Detail);
    public string? CurrentSessionId => _sessionId;
    public ConnectionState Connection { get; private set; } = new(false, false, "");
    public event Action? ConnectionStateChanged;
    private void SetConnection(bool connected, bool connecting, string detail)
    {
        Connection = new(connected, connecting, detail);
        ConnectionStateChanged?.Invoke();
    }

    public string DisplayName(string providerId) => "Codex Desktop";
    public Capability Capabilities(string providerId) =>
        (window is IDesktopImageUpload ? Capability.ImageUpload : Capability.None) |
        (window is IDesktopDictationWindow ? Capability.Dictation : Capability.None);

    public void Start()
    {
        _worker ??= Task.Run(RunAsync);
        RequestReconnect();
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                if (_shutdown.IsCancellationRequested) break;
                try { await work(); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    var message = ErrorText(error);
                    if (_sessionId == null) SetConnection(false, false, message);
                    OpeningFailed?.Invoke(message);
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private sealed class ChatError(string message) : Exception(message);

    private static string ErrorText(Exception error)
    {
        if (error is ChatError) return error.Message;
        Log.Warning($"Desktop chat automation failed ({error.GetType().Name}, {error.HResult})");
        return Unavailable;
    }

    private DesktopChatPage? Read() => DesktopChatPage.Parse(window.Read());

    private static bool SameConversation(DesktopChatPage left, DesktopChatPage right) =>
        left.Editor == right.Editor && left.Mode == right.Mode && left.Title == right.Title;

    // The overlay calls this on its idle timer. All UI Automation and MCP reads
    // stay on the chat worker, and slow reads cannot build up a backlog.
    public void CheckActiveChat(string sessionId)
    {
        if (Interlocked.Exchange(ref _checkingWindow, 1) != 0) return;
        _queue.Writer.TryWrite(async () =>
        {
            try
            {
                if (!_followWindow || _sessionId != sessionId || _target == null ||
                    window.IsCurrent(_target.DocumentTitle, _target.Editor)) return;
                var page = TryRead();
                if (page == null || page.NeedsInput || SameConversation(page, _target)) return;
                // The title, composer and history can change on different frames.
                await Task.Delay(250, _shutdown.Token);
                var next = TryRead();
                if (next == null || next.NeedsInput || !SameConversation(page, next) ||
                    page.LastUserId != next.LastUserId)
                    return;
                var match = _tools != null ? await MatchActiveAsync(next) : null;
                lock (_gate)
                {
                    if (_turn != null || _recording != null || _shutdown.IsCancellationRequested) return;
                }
                SessionChanged?.Invoke(null);
                await ConnectAsync(next, match?.Chat, match?.History.Messages ?? next.Messages, null, false);
            }
            finally { Interlocked.Exchange(ref _checkingWindow, 0); }
        });
    }

    private DesktopChatPage Current(string sessionId)
    {
        if (_sessionId != sessionId || _target is null) throw new ChatError(Changed);
        var page = Read() ?? throw new ChatError(Unavailable);
        if (!SameConversation(page, _target))
            throw new ChatError(Changed);
        return page;
    }

    public void Show() => _queue.Writer.TryWrite(() => { window.Show(); return Task.CompletedTask; });
    public void RequestReconnect() => Navigate(null, null);
    public void OpenChat(string providerId) => Navigate(_sessionId, null);
    public void OpenRecentChat(string sessionId, RecentChat chat) => Navigate(sessionId, chat);

    private void Navigate(string? sessionId, RecentChat? chat, ChatProject? project = null, bool resumeLatest = false)
    {
        // Attaching/reconnecting only observes the current window. Only an explicit
        // New chat or conversation selection can submit a setup message.
        var prompt = sessionId != null && !resumeLatest ? OpeningPrompt : null;
        CancelRecording();
        RequestStopReply();
        _queue.Writer.TryWrite(async () =>
        {
            if (sessionId != null && sessionId != _sessionId) throw new ChatError(Changed);
            DesktopChatPage? previous = null;
            if (resumeLatest)
            {
                var recent = await ListRecentChatsAsync(sessionId!, project);
                chat = recent.Chats.FirstOrDefault(c => !c.StartsChat);
                previous = recent.Sidebar;
            }
            if (chat != null && _chats.TryGetValue(chat.Target, out var selected))
            {
                ToolHistory history;
                try { history = await ReadToolAsync(selected, _shutdown.Token); }
                catch (Exception) when (!_shutdown.IsCancellationRequested) { throw new ChatError(ToolError); }
                SessionChanged?.Invoke(null);
                await ConnectAsync(null, selected, history.Messages, prompt, false);
                return;
            }
            if (sessionId != null && previous == null)
                previous = _selected != null || _target == null ? Read() ?? throw new ChatError(Unavailable) : Current(sessionId);
            if (previous != null)
            {
                if (project != null && chat == null)
                {
                    previous = await RevealProjectsAsync(previous, project);
                    chat = ProjectAction(previous, project);
                }
                var id = chat == null ? previous.NewChat :
                    previous.Chats.FirstOrDefault(x => x.Target == chat.Target && x.Title == chat.Title
                        && x.Project == chat.Project && x.StartsChat == chat.StartsChat)?.Target;
                if (id == null) throw new ChatError("Expand the desktop sidebar and try again.");
                if (chat?.IsCurrent != true) window.Invoke(id);
            }
            // A project switch is navigation on the existing connection. Keep
            // the previous session available for recovery until the target is verified.
            if (!resumeLatest)
            {
                _sessionId = null;
                _target = null;
                _selected = null;
                SessionChanged?.Invoke(null);
                SetConnection(false, true, "Connecting to Codex Desktop…");
                ConnectionChanged?.Invoke(false);
                StatusChanged?.Invoke("Connecting to Codex Desktop…");
            }
            var hosted = sessionId == null && await RefreshToolsAsync();
            var deadline = Environment.TickCount64 + 5_000;
            IReadOnlyList<ChatMessage>? lastHistory = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (resumeLatest && Environment.TickCount64 >= deadline) break;
                if (attempt > 0 || (previous != null && !resumeLatest))
                    await Task.Delay(resumeLatest ? 80 : 220, _shutdown.Token);
                var page = resumeLatest && chat?.IsCurrent == true && attempt == 0 ? previous :
                    hosted ? TryRead() : Read();
                if (page == null && hosted)
                {
                    await ConnectAsync(null, null, [], null, false);
                    return;
                }
                if (page == null) continue;
                if (previous != null && chat?.IsCurrent != true && page.Editor == previous.Editor &&
                    page.Title == previous.Title && (previous.LastUserId != null || chat is { StartsChat: false })) continue;
                if (chat is { StartsChat: false } && page.Title != chat.Title) continue;
                if (chat is { StartsChat: true, Project.Length: > 0 } &&
                    (page.DraftProject != chat.Project || page.Project?.Source != chat.Scope?.Source)) continue;
                var match = hosted ? await MatchActiveAsync(page) : null;
                var fresh = previous != null && (chat == null || chat.StartsChat);
                if (fresh && (page.LastUserId != null || page.Messages.Count > 0)) continue;
                if (fresh && chat == null && page.ConversationTitle.Length != 0) continue;
                if (resumeLatest && chat is { StartsChat: false })
                {
                    // A ChatGPT project can contain Codex conversations. The
                    // selected sidebar row identifies the project, not the model.
                    if (page.Project is { } scope ? !SameProjectName(project!, scope) : page.Mode != project!.Source) continue;
                    // Wait briefly for history after the title changes. Empty or
                    // streaming chats can still be opened when nothing will be sent.
                    if (attempt < 5 && !chat.IsCurrent &&
                        (page.Messages.Count == 0 || page.LastUserId == previous?.LastUserId)) continue;
                }
                if (chat is { StartsChat: false } && prompt is { IsNone: false })
                {
                    // Wait for the selected thread to populate before checking for a duplicate.
                    if (!page.Messages.Any(m => m.IsUser) || page.Stop != null) continue;
                    if (lastHistory == null || !lastHistory.SequenceEqual(page.Messages))
                    {
                        lastHistory = page.Messages;
                        continue;
                    }
                }
                if (resumeLatest) SessionChanged?.Invoke(null);
                await ConnectAsync(page, match?.Chat, match?.History.Messages ?? page.Messages, prompt, fresh, project ?? chat?.Scope);
                return;
            }
            throw new ChatError(resumeLatest ? "Could not load this conversation. No prompt was sent." : Unavailable);
        });
    }

    private DesktopChatPage? TryRead()
    {
        try { return Read(); }
        catch (Exception) { return null; }
    }

    private async Task ConnectAsync(DesktopChatPage? page, ToolChat? chat, IReadOnlyList<ChatMessage> history,
        ChatPrompt? prompt, bool fresh, ChatProject? project = null)
    {
        _target = page;
        // Explicit background MCP selections stay pinned, even when an image or
        // dictation later needs to locate the corresponding visible editor.
        _followWindow = page != null;
        _selected = chat;
        _sessionId = Guid.NewGuid().ToString("N");
        var title = chat?.Title ?? page?.ConversationTitle;
        var scope = chat?.Scope ?? project ?? page?.Project;
        _sendModel = null;
        if (prompt is { IsNone: false } && !string.IsNullOrWhiteSpace(prompt.Text))
        {
            var sent = (chat != null && _promptHistory.Contains(chat.Key, prompt.Text)) ||
                PromptHistory.Matches(history, prompt.Text);
            if (!sent)
            {
                SetConnection(false, true, "Sending the opening prompt…");
                StatusChanged?.Invoke("Sending the opening prompt…");
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                lock (_gate) _turn = setup;
                try
                {
                    await SendAsync(new ChatRequest(_sessionId, prompt.Text, []), setup.Token, opening: true);
                    page = _target;
                    if (fresh) title = page?.ConversationTitle;
                }
                catch
                {
                    _sessionId = null;
                    ConnectionChanged?.Invoke(false);
                    throw;
                }
                finally { lock (_gate) _turn = null; }
            }
            if (chat != null) _promptHistory.Remember(chat.Key, prompt.Text, prompt.Name);
            else if (sent) history = PromptHistory.WithoutPrompt(history, prompt.Text);
        }
        if (chat != null) history = _promptHistory.VisibleHistory(chat.Key, history);
        history = history.Select(DesktopReply.Format).ToList();
        var label = chat?.Label ?? page?.Label ?? ChooseChat;
        if (page != null) CacheProjects(page);
        SetConnection(true, false, label);
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(_sessionId, Id, history, label, title, scope));
        PublishCurrentModel(page);
    }

    public void RequestRecentChats(string sessionId, ChatProject? project = null) => _queue.Writer.TryWrite(async () =>
    {
        try
        {
            if (_sessionId != sessionId) throw new ChatError(Changed);
            var (chats, _) = await ListRecentChatsAsync(sessionId, project);
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 && project == null ? "Expand the desktop sidebar and try again." : "");
        }
        catch (Exception error) { RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
    });

    private async Task<(List<RecentChat> Chats, DesktopChatPage? Sidebar)> ListRecentChatsAsync(string sessionId, ChatProject? project)
    {
        if (await RefreshToolsAsync(project))
        {
            var chats = _chats.Values.Where(c => project == null || c.Scope == project)
                .OrderByDescending(c => c.UpdatedAt)
                .Select(c => new RecentChat(c.Title, c.Key, _promptHistory.Names(c.Key), c.Key == _selected?.Key,
                    c.Project.Length == 0 ? c.Mode : $"{c.Mode} · {c.Project}", Scope: c.Scope)).ToList();
            if (project == null && TryRead() is { } visible) chats.AddRange(visible.Chats.Where(c => c.StartsChat));
            return (chats, null);
        }
        if (_selected != null || _target == null) throw new ChatError(ToolError);
        var page = await SidebarChatsAsync(sessionId, project);
        var sidebar = page.Chats;
        if (project == null) return (sidebar, page);
        var unique = _projects.Count(p => SameProjectName(project, p)) == 1 &&
            sidebar.Count(c => c.StartsChat && SameProjectName(project, c.Scope)) <= 1;
        return (sidebar.Where(c => c.Scope == project || (unique && SameProjectName(project, c.Scope))).ToList(), page);
    }

    public void RequestSend(ChatRequest request)
    {
        lock (_gate)
        {
            if (_turn != null || _recording != null)
            {
                SendFinished?.Invoke(false, request.Text, Busy);
                return;
            }
            var turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            _queue.Writer.TryWrite(async () =>
            {
                try { await SendAsync(request, turn.Token); }
                finally
                {
                    lock (_gate) _turn = null;
                    turn.Dispose();
                }
            });
        }
    }

    public void RequestStopReply()
    {
        lock (_gate) _turn?.Cancel();
    }

    private static string Normalize(string text) => text.ReplaceLineEndings("\n").Trim();

    private void PublishReply(ChatMessage message)
    {
        var reply = DesktopReply.Format(message);
        ResponseChanged?.Invoke("", reply.Text);
        ResponseHtmlChanged?.Invoke(reply.Html, []);
    }

    private static bool MatchesRequest(DesktopChatPage page, ChatRequest request)
    {
        var question = page.Messages.LastOrDefault(m => m.IsUser);
        if (question == null) return false;
        return MatchesQuestion(Normalize(question.Text), Normalize(request.Text));
    }

    // Codex can expose the message time as a separate line before Copy message.
    private static bool MatchesQuestion(string visible, string expected) =>
        visible == expected || (visible.StartsWith(expected + "\n", StringComparison.Ordinal)
            && TimeOnly.TryParse(visible[(expected.Length + 1)..], out _));

    private async Task SendAsync(ChatRequest request, CancellationToken token, bool opening = false)
    {
        using var images = new DesktopImageFiles();
        bool submitted = false;
        string? userId = null;
        DesktopChatPage? before = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_sessionId != request.SessionId) throw new ChatError(Changed);
            if (_selected != null)
            {
                if (request.Pictures.Count == 0)
                {
                    await SendToolAsync(_selected, request, token, opening);
                    return;
                }
                var history = await ReadToolAsync(_selected, token, 1);
                if (!history.Idle) throw new ChatError(Busy);
                if (Read() is not { } visible || !MatchesHistory(visible, _selected, history) ||
                    IdentifyVisible(visible)?.Key != _selected.Key)
                    throw new ChatError(OpenForImages);
                _target = visible;
            }
            if (_target == null) throw new ChatError(ChooseChat);
            before = Current(request.SessionId);
            if (request.Pictures.Count != 0 && window is not IDesktopImageUpload) throw new ChatError("This chat site does not accept screenshots");
            if (before.NeedsInput) throw new ChatError(NeedsInput);
            if (before.Stop != null) throw new ChatError(Busy);
            if (before.HasAttachments || !string.IsNullOrWhiteSpace(window.Draft(before.Editor)))
                throw new ChatError(Draft);

            if (request.Pictures.Count > 0)
            {
                ResponseChanged?.Invoke("Attaching screenshots…", "");
                try
                {
                    await images.WriteAsync(request.Pictures, token);
                    await ((IDesktopImageUpload)window).AttachAsync(before.Editor, images.Files, token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Log.Warning($"Desktop upload failed ({error.GetType().Name}, {error.HResult})");
                    throw new ChatError(ImageError);
                }
                for (int attempt = 0; ; attempt++)
                {
                    await Task.Delay(250, token);
                    var ready = Current(request.SessionId);
                    if (ready.NeedsInput || ready.Stop != null || ready.LastUserId != before.LastUserId) throw new ChatError(Changed);
                    if (ready.HasExactly(images.Files) && !ready.Uploading) break;
                    if (attempt >= 119) throw new ChatError(ImageError);
                }
                if (!string.IsNullOrWhiteSpace(window.Draft(before.Editor))) throw new ChatError(Draft);
            }
            token.ThrowIfCancellationRequested();
            try { await window.SetDraftAsync(before.Editor, request.Text, token); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warning($"Desktop paste failed ({error.GetType().Name}, {error.HResult})");
                throw new ChatError("Check the draft in Codex Desktop. LiveAI could not send it.");
            }
            for (int i = 0; i < 15; i++)
            {
                await Task.Delay(120, token);
                var page = Current(request.SessionId);
                if (page.NeedsInput) throw new ChatError(NeedsInput);
                if (page.Stop != null || page.LastUserId != before.LastUserId) throw new ChatError(Changed);
                if (!page.HasExactly(images.Files)) throw new ChatError(ImageError);
                if (page.Uploading) continue;
                if (Normalize(window.Draft(page.Editor)) != Normalize(request.Text)) throw new ChatError(Draft);
                if (page.Send == null) continue;
                token.ThrowIfCancellationRequested();
                window.Invoke(page.Send);
                submitted = true;
                break;
            }
            if (!submitted) throw new ChatError("Check the draft in Codex Desktop. LiveAI could not send it.");
            if (!opening) SendFinished?.Invoke(true, request.Text, "");
            ChatMessage? last = null;
            int missing = 0;
            for (int i = 0; i < 1200; i++)
            {
                await Task.Delay(500, token);
                var page = Read();
                if (page?.LastUserId == null || page.LastUserId == before.LastUserId)
                {
                    if (++missing >= (userId == null ? 30 : 5)) throw new ChatError(Changed);
                    continue;
                }
                missing = 0;
                if (page.LastUserId != userId)
                {
                    // A first send can replace the editor. Persisting the response can
                    // also replace the provisional user bubble. Verify the text in both cases.
                    if ((userId != null && _target?.Editor != page.Editor) || !MatchesRequest(page, request))
                        throw new ChatError(Changed);
                    userId = page.LastUserId;
                    images.Dispose();
                }
                _target = page;
                if (page.NeedsInput)
                {
                    if (opening) throw new ChatError(NeedsInput);
                    ResponseChanged?.Invoke(NeedsInput, "");
                    continue;
                }
                if (page.Messages.LastOrDefault() is not { IsUser: false } reply) continue;
                if (reply != last)
                {
                    last = reply;
                    if (!opening) PublishReply(reply);
                }
                if (page.Stop != null || !page.ReplyComplete) continue;
                if (opening) return;
                var label = _selected?.Label ?? page.Label;
                if (page.ConversationTitle.Length > 0) ConversationTitleChanged?.Invoke(request.SessionId, page.ConversationTitle);
                SetConnection(true, false, label);
                StatusChanged?.Invoke(label);
                ResponseFinished?.Invoke(true, "");
                return;
            }
            throw new ChatError("The desktop reply timed out.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (opening) throw new ChatError("Stopped");
            try
            {
                // Never stop another turn, even when cancellation races the first poll.
                if (!_shutdown.IsCancellationRequested && submitted && Read() is { Stop: { } stop } current &&
                    current.LastUserId != null && current.LastUserId != before?.LastUserId &&
                    (userId == null || current.LastUserId == userId) && MatchesRequest(current, request))
                    window.Invoke(stop);
                ResponseFinished?.Invoke(false, "Stopped");
            }
            catch (Exception error) { ResponseFinished?.Invoke(false, ErrorText(error)); }
        }
        catch (Exception error)
        {
            if (opening) throw;
            if (submitted) ResponseFinished?.Invoke(false, ErrorText(error));
            else SendFinished?.Invoke(false, request.Text, ErrorText(error));
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancelRecording();
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        if (_worker != null) await _worker;
        if (_tools != null) await _tools.DisposeAsync();
        _shutdown.Dispose();
    }
}
