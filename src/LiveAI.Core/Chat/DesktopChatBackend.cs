using System.Threading.Channels;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>Attaches to the open desktop chat. No app launch, profile, prompt injection or CLI.</summary>
public sealed class DesktopChatBackend(IDesktopChatWindow window) : IChatBackend, IChatHistory
{
    public const string Id = "codex-desktop";
    private const string Unavailable = "Open a chat in Codex Desktop and reconnect.";
    private const string Changed = "The desktop chat changed. Reconnect before sending.";
    private const string NeedsInput = "Respond to the pending question in Codex Desktop.";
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

    public string DisplayName(string providerId) => "Codex Desktop";
    public Capability Capabilities(string providerId) => Capability.None;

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
                catch (Exception error) { OpeningFailed?.Invoke(ErrorText(error)); }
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
        RequestStopReply();
        _queue.Writer.TryWrite(async () =>
        {
            var previous = sessionId == null ? null : Current(sessionId);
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
            SessionChanged?.Invoke(null);
            ConnectionChanged?.Invoke(false);
            StatusChanged?.Invoke("Connecting to Codex Desktop…");
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (previous != null || attempt > 0) await Task.Delay(220, _shutdown.Token);
                var page = Read();
                if (page == null) continue;
                if (previous != null && chat?.IsCurrent != true && page.Editor == previous.Editor) continue;
                if (chat is { StartsChat: false } && page.Title != chat.Title) continue;
                if (chat is { StartsChat: true, Project.Length: > 0 } && page.Title != chat.Project) continue;
                _target = page;
                _sessionId = Guid.NewGuid().ToString("N");
                ConnectionChanged?.Invoke(true);
                StatusChanged?.Invoke(page.Label);
                SessionChanged?.Invoke(new ChatSession(_sessionId, Id, page.Messages, page.Label));
                return;
            }
            throw new ChatError(Unavailable);
        });
    }

    public void RequestRecentChats(string sessionId) => _queue.Writer.TryWrite(() =>
    {
        try
        {
            var chats = Current(sessionId).Chats;
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "Expand the desktop sidebar and try again." : "");
        }
        catch (Exception error) { RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
        return Task.CompletedTask;
    });

    public void RequestSend(ChatRequest request)
    {
        lock (_gate)
        {
            if (_turn != null)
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
        bool submitted = false;
        string? userId = null;
        DesktopChatPage? before = null;
        try
        {
            token.ThrowIfCancellationRequested();
            before = Current(request.SessionId);
            if (request.Pictures.Count != 0) throw new ChatError("This chat site does not accept screenshots");
            if (before.NeedsInput) throw new ChatError(NeedsInput);
            if (before.Stop != null) throw new ChatError(Busy);
            if (before.HasAttachments || !string.IsNullOrWhiteSpace(window.Draft(before.Editor)))
                throw new ChatError(Draft);

            token.ThrowIfCancellationRequested();
            window.SetDraft(before.Editor, request.Text);
            for (int i = 0; i < 15; i++)
            {
                await Task.Delay(120, token);
                var page = Current(request.SessionId);
                if (page.NeedsInput) throw new ChatError(NeedsInput);
                if (page.Stop != null || page.HasAttachments || page.LastUserId != before.LastUserId) throw new ChatError(Changed);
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
                StatusChanged?.Invoke(page.Label);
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
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        if (_worker != null) await _worker;
        _shutdown.Dispose();
    }
}
