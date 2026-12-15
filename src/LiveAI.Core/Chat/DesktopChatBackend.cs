using System.Threading.Channels;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>Attaches to the open desktop chat. No app launch, profile, prompt injection or CLI.</summary>
public sealed partial class DesktopChatBackend(IDesktopChatWindow window) : IChatBackend, IChatHistory, IModelPicker, IChatDictation
{
    public const string Id = "codex-desktop";
    private const string Unavailable = "Open a chat in Codex Desktop and reconnect.";
    private const string Changed = "The desktop chat changed. Reconnect before sending.";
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

    public event Action<string>? StatusChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;
    public event Action<string, string>? ResponseChanged;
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

    private DesktopChatPage Current(string sessionId)
    {
        if (_sessionId != sessionId || _target is null) throw new ChatError(Changed);
        var page = Read() ?? throw new ChatError(Unavailable);
        if (page.Editor != _target.Editor || page.Mode != _target.Mode || page.Title != _target.Title)
            throw new ChatError(Changed);
        return page;
    }

    public void Show() => _queue.Writer.TryWrite(() => { window.Show(); return Task.CompletedTask; });
    public void RequestReconnect() => Navigate(null, null);
    public void OpenChat(string providerId) => Navigate(_sessionId, null);
    public void OpenRecentChat(string sessionId, RecentChat chat) => Navigate(sessionId, chat);

    private void Navigate(string? sessionId, RecentChat? chat)
    {
        CancelRecording();
        RequestStopReply();
        _queue.Writer.TryWrite(async () =>
        {
            if (sessionId != null && sessionId != _sessionId) throw new ChatError(Changed);
            if (chat != null && _chats.TryGetValue(chat.Target, out var selected))
            {
                ToolHistory history;
                try { history = await ReadToolAsync(selected, _shutdown.Token); }
                catch (Exception) when (!_shutdown.IsCancellationRequested) { throw new ChatError(ToolError); }
                SessionChanged?.Invoke(null);
                Connect(null, selected, history.Messages);
                return;
            }
            DesktopChatPage? previous = null;
            if (sessionId != null)
                previous = _selected != null || _target == null ? Read() ?? throw new ChatError(Unavailable) : Current(sessionId);
            if (previous != null)
            {
                var id = chat == null ? previous.NewChat :
                    previous.Chats.FirstOrDefault(x => x.Target == chat.Target && x.Title == chat.Title
                        && x.Project == chat.Project && x.StartsChat == chat.StartsChat)?.Target;
                if (id == null) throw new ChatError("Expand the desktop sidebar and try again.");
                if (chat?.IsCurrent != true) window.Invoke(id);
            }
            _sessionId = null;
            _target = null;
            _selected = null;
            SessionChanged?.Invoke(null);
            SetConnection(false, true, "Connecting to Codex Desktop…");
            ConnectionChanged?.Invoke(false);
            StatusChanged?.Invoke("Connecting to Codex Desktop…");
            var hosted = sessionId == null && await RefreshToolsAsync();
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (previous != null || attempt > 0) await Task.Delay(220, _shutdown.Token);
                var page = hosted ? TryRead() : Read();
                if (page == null && hosted)
                {
                    Connect(null, null, []);
                    return;
                }
                if (page == null) continue;
                if (previous != null && chat?.IsCurrent != true && page.Editor == previous.Editor) continue;
                if (chat is { StartsChat: false } && page.Title != chat.Title) continue;
                if (chat is { StartsChat: true, Project.Length: > 0 } && page.Title != chat.Project) continue;
                var match = hosted ? await MatchActiveAsync(page) : null;
                Connect(page, match, page.Messages);
                return;
            }
            throw new ChatError(Unavailable);
        });
    }

    private DesktopChatPage? TryRead()
    {
        try { return Read(); }
        catch (Exception) { return null; }
    }

    private void Connect(DesktopChatPage? page, ToolChat? chat, IReadOnlyList<ChatMessage> history)
    {
        _target = page;
        _selected = chat;
        _sessionId = Guid.NewGuid().ToString("N");
        var label = chat?.Label ?? page?.Label ?? ChooseChat;
        SetConnection(true, false, label);
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(_sessionId, Id, history, label));
        PublishCurrentModel(page);
    }

    public void RequestRecentChats(string sessionId) => _queue.Writer.TryWrite(async () =>
    {
        try
        {
            if (_sessionId != sessionId) throw new ChatError(Changed);
            List<RecentChat> chats;
            if (await RefreshToolsAsync())
            {
                chats = _chats.Values.Select(c => new RecentChat(c.Title, c.Key, [], c.Key == _selected?.Key,
                    c.Project.Length == 0 ? c.Mode : $"{c.Mode} · {c.Project}")).ToList();
                if (TryRead() is { } page) chats.AddRange(page.Chats.Where(c => c.StartsChat));
            }
            else if (_selected != null || _target == null) throw new ChatError(ToolError);
            else chats = Current(sessionId).Chats;
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "Expand the desktop sidebar and try again." : "");
        }
        catch (Exception error) { RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
    });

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

    private static bool MatchesRequest(DesktopChatPage page, ChatRequest request)
    {
        var question = page.Messages.LastOrDefault(m => m.IsUser);
        if (question == null) return false;
        var text = Normalize(question.Text);
        var expected = Normalize(request.Text);
        // Codex sometimes includes a timestamp after the user message.
        return text == expected || (text.StartsWith(expected + "\n", StringComparison.Ordinal)
            && TimeOnly.TryParse(text[(expected.Length + 1)..], out _));
    }

    private async Task SendAsync(ChatRequest request, CancellationToken token)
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
                    await SendToolAsync(_selected, request, token);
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
            SendFinished?.Invoke(true, request.Text, "");
            string last = "";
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
                    ResponseChanged?.Invoke(NeedsInput, last);
                    continue;
                }
                if (page.Messages.LastOrDefault() is not { IsUser: false } reply) continue;
                if (reply.Text != last)
                {
                    last = reply.Text;
                    ResponseChanged?.Invoke("", last);
                }
                if (page.Stop != null || !page.ReplyComplete) continue;
                var label = _selected?.Label ?? page.Label;
                SetConnection(true, false, label);
                StatusChanged?.Invoke(label);
                ResponseFinished?.Invoke(true, "");
                return;
            }
            throw new ChatError("The desktop reply timed out.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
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
