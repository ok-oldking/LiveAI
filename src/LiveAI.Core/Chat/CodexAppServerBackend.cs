using System.Text.Json;
using System.Threading.Channels;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>
/// Experimental: local Codex chats through <c>codex app-server</c>, without driving the desktop window.
/// Messages go into the chat's queue, so Codex Desktop runs them when it has the chat open and
/// shows them live. When no app picks a message up, LiveAI runs it in its own app server.
/// </summary>
public sealed class CodexAppServerBackend : IChatBackend, IChatHistory, IModelPicker
{
    public const string Id = "codex-app";
    private const string Source = "Codex";
    private const string Busy = "Finish the current Codex reply first.";
    private const string NoProject = "Choose a project before starting a chat.";
    private const string Unavailable = "Could not reach the Codex app server.";
    internal static TimeSpan PickupWait = TimeSpan.FromSeconds(6);
    internal static TimeSpan PollInterval = TimeSpan.FromMilliseconds(700);
    internal static TimeSpan ReplyTimeout = TimeSpan.FromMinutes(20);

    private readonly Func<CancellationToken, Task<ICodexAppServer>> _connect;
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly Channel<(string Method, JsonElement Params)> _events = Channel.CreateUnbounded<(string, JsonElement)>();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private Task? _worker;
    private ICodexAppServer? _server;
    private CancellationTokenSource? _turn;
    private volatile string? _sessionId;
    private Conversation? _current;
    private IReadOnlyList<ChatProject> _projects = [];
    private string _model = "";

    /// <summary>A saved chat, or a draft that becomes one when the first message is sent.</summary>
    private sealed record Conversation(string? ThreadId, string Title, ChatProject? Project);

    public CodexAppServerBackend() : this(async token => await CodexAppServer.StartAsync(token)) { }

    internal CodexAppServerBackend(Func<CancellationToken, Task<ICodexAppServer>> connect) => _connect = connect;

    public ChatPrompt? OpeningPrompt { get; set; }
    /// <summary>The chat (thread ID) to open at start, such as the one open when LiveAI last closed.</summary>
    public string RestoreChat { get; set; } = "";
    /// <summary>A saved chat was opened or created; the thread ID to reopen next time.</summary>
    public event Action<string>? ChatOpened;

    public event Action<string>? StatusChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;
    public event Action<string, string>? ResponseChanged;
    public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    public event Action<bool, string>? ResponseFinished;
    public event Action<string, IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    public event Action<string, string>? ConversationTitleChanged;
    public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;

    public string DisplayName(string providerId) => "Codex";
    public Capability Capabilities(string providerId) => Capability.ImageUpload;

    public void Start()
    {
        _worker ??= Task.Run(RunAsync);
        RequestReconnect();
    }

    public void Show() { }

    private sealed class ChatError(string message) : Exception(message);

    private static string ErrorText(Exception error)
    {
        if (error is ChatError) return error.Message;
        if (error is CodexAppServerException)
        {
            Log.Warning($"Codex app server: {error.Message}");
            return error.Message;
        }
        Log.Warning($"Codex app server request failed ({error.GetType().Name}).");
        return Unavailable;
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try { await work(); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    if (error is CodexAppServerException { Refused: false }) await DropServerAsync();
                    OpeningFailed?.Invoke(ErrorText(error));
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private void Enqueue(Func<Task> work) => _queue.Writer.TryWrite(work);

    private async Task<ICodexAppServer> ServerAsync()
    {
        if (_server != null) return _server;
        StatusChanged?.Invoke("Connecting to Codex…");
        var server = await _connect(_shutdown.Token);
        server.Notified += (method, parameters) => _events.Writer.TryWrite((method, parameters));
        return _server = server;
    }

    private async Task DropServerAsync()
    {
        var server = _server;
        _server = null;
        if (server != null) await server.DisposeAsync();
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken? token = null)
    {
        var server = await ServerAsync();
        return await server.CallAsync(method, parameters, token ?? _shutdown.Token);
    }

    // Connection and navigation

    /// <summary>Reconnects to the open chat; at start, to <see cref="RestoreChat"/>. Falls back to the latest chat.</summary>
    public void RequestReconnect() => Enqueue(async () =>
    {
        var reopen = _current;
        _sessionId = null;
        SessionChanged?.Invoke(null);
        ConnectionChanged?.Invoke(false);
        await DropServerAsync();
        if (reopen is { ThreadId: null, Project: { } project })
        {
            Connect(new Conversation(null, "", project), []);
            return;
        }
        var threadId = reopen?.ThreadId ?? (RestoreChat.Length > 0 ? RestoreChat : null);
        if (threadId != null)
        {
            try
            {
                await OpenThreadAsync(threadId);
                return;
            }
            catch (CodexAppServerException error) when (error.Refused)
            {
                Log.Info("Could not reopen the last Codex chat; opening the latest one.");
            }
        }
        var latest = (await ListThreadsAsync(null, 1)).FirstOrDefault();
        if (latest.ValueKind == JsonValueKind.Object) await OpenThreadAsync(latest.Str("id"));
        else Connect(new Conversation(null, "", null), []);
    });

    /// <summary>Starts a chat in the current project, sending the opening prompt if one is chosen.</summary>
    public void OpenChat(string providerId) => Enqueue(() => StartChatAsync(_current?.Project));

    public void OpenProjectChat(string sessionId, ChatProject project) => Enqueue(() =>
        sessionId == _sessionId ? StartChatAsync(project) : Task.CompletedTask);

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
        sessionId == _sessionId ? OpenThreadAsync(chat.Target) : Task.CompletedTask);

    /// <summary>Opens the project's latest chat, or an empty draft. Nothing is sent.</summary>
    public void SwitchProject(string sessionId, ChatProject project) => Enqueue(async () =>
    {
        if (sessionId != _sessionId) return;
        var latest = (await ListThreadsAsync(project.Id, 1)).FirstOrDefault();
        if (latest.ValueKind == JsonValueKind.Object) await OpenThreadAsync(latest.Str("id"));
        else Connect(new Conversation(null, "", project), []);
    });

    private async Task StartChatAsync(ChatProject? project)
    {
        if (project == null) throw new ChatError(NoProject);
        var prompt = OpeningPrompt is { IsNone: false } chosen && chosen.Text.Trim().Length > 0 ? chosen : null;
        if (prompt == null)
        {
            Connect(new Conversation(null, "", project), []);
            return;
        }
        _sessionId = null;
        SessionChanged?.Invoke(null);
        StatusChanged?.Invoke("Sending the opening prompt…");
        var threadId = await CreateThreadAsync(project);
        var turn = await RunTurnAsync(threadId, prompt.Text, [], _shutdown.Token, publish: false);
        if (turn.Error != null) throw new ChatError(turn.Error);
        await OpenThreadAsync(threadId, hidePrompt: prompt.Text);
    }

    private async Task OpenThreadAsync(string threadId, string? hidePrompt = null)
    {
        var thread = await ReadThreadAsync(threadId, _shutdown.Token);
        IReadOnlyList<ChatMessage> history = CodexThreads.History(thread);
        if (hidePrompt != null) history = PromptHistory.WithoutPrompt(history, hidePrompt);
        if (thread.Str("model") is { Length: > 0 } model) _model = model;
        Connect(new Conversation(threadId, CodexThreads.Title(thread), CodexThreads.Project(thread)),
            history.Select(CodexReply.Format).ToList());
        ChatOpened?.Invoke(threadId);
    }

    private void Connect(Conversation conversation, IReadOnlyList<ChatMessage> history)
    {
        _current = conversation;
        var session = Guid.NewGuid().ToString("N");
        _sessionId = session;
        var label = conversation.Project is { } project ? $"Codex · {project.Name}" : "Codex";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, history, label, conversation.Title, conversation.Project));
        ModelStateChanged?.Invoke(session, new ModelPickerState([], _model));
    }

    private async Task<string> CreateThreadAsync(ChatProject project)
    {
        object parameters = _model.Length > 0 ? new { cwd = project.Id, model = _model } : new { cwd = project.Id };
        var thread = (await CallAsync("thread/start", parameters)).Prop("thread");
        return thread.Str("id") is { Length: > 0 } id ? id : throw new ChatError(Unavailable);
    }

    private async Task<List<JsonElement>> ListThreadsAsync(string? cwd, int limit)
    {
        object parameters = cwd == null ? new { limit } : new { limit, cwd };
        return (await CallAsync("thread/list", parameters)).Items("data").ToList();
    }

    // History

    public void RequestProjects(string sessionId) => Enqueue(async () =>
    {
        try
        {
            _projects = CodexThreads.Projects(await ListThreadsAsync(null, 200));
            ProjectsLoaded?.Invoke(sessionId, _projects, _projects.Count > 0 ? "" : "No Codex projects yet");
        }
        catch (Exception error) when (!_shutdown.IsCancellationRequested)
        {
            ProjectsLoaded?.Invoke(sessionId, [], ErrorText(error));
        }
    });

    public void RequestRecentChats(string sessionId, ChatProject? project = null) => Enqueue(async () =>
    {
        try
        {
            var threads = await ListThreadsAsync(project?.Id, 50);
            var chats = threads.Select(thread =>
            {
                var scope = CodexThreads.Project(thread);
                return new RecentChat(CodexThreads.Title(thread), thread.Str("id"), [],
                    thread.Str("id") == _current?.ThreadId, scope == null ? Source : $"{Source} · {scope.Name}", Scope: scope);
            }).ToList();
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "No recent chats" : "");
        }
        catch (Exception error) when (!_shutdown.IsCancellationRequested)
        {
            RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error));
        }
    });

    // Models

    public void RequestModelOptions(string sessionId) => Enqueue(async () =>
    {
        try
        {
            var models = (await CallAsync("model/list", new { })).Items("data")
                .Select(m => (Id: m.Str("id", m.Str("model")), Label: m.Str("displayName")))
                .Where(m => m.Id.Length > 0)
                .Select(m => new ModelOption(m.Id, m.Label.Length > 0 ? m.Label : m.Id)).ToList();
            if (sessionId == _sessionId) ModelStateChanged?.Invoke(sessionId, new ModelPickerState(models, _model));
        }
        catch (Exception error) when (!_shutdown.IsCancellationRequested) { ModelSelected?.Invoke(false, ErrorText(error)); }
    });

    /// <summary>Applies to new chats and to messages LiveAI runs. Codex Desktop keeps the chat's own model.</summary>
    public void RequestSelectModel(string sessionId, string modelId, string thinkingId) => Enqueue(() =>
    {
        _model = modelId;
        ModelSelected?.Invoke(true, "");
        return Task.CompletedTask;
    });

    // Sending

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
            Enqueue(async () =>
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

    private async Task SendAsync(ChatRequest request, CancellationToken token)
    {
        if (request.SessionId != _sessionId || _current is not { } conversation)
        {
            SendFinished?.Invoke(false, request.Text, "The chat changed. Check the conversation before retrying.");
            return;
        }
        string threadId;
        try
        {
            threadId = conversation.ThreadId ?? await CreateThreadAsync(conversation.Project ?? throw new ChatError(NoProject));
            _current = conversation with { ThreadId = threadId };
            if (conversation.ThreadId == null) ChatOpened?.Invoke(threadId);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SendFinished?.Invoke(false, request.Text, ErrorText(error));
            return;
        }
        var turn = await RunTurnAsync(threadId, request.Text, request.Pictures, token, publish: true,
            sent: () => SendFinished?.Invoke(true, request.Text, ""),
            notSent: message => SendFinished?.Invoke(false, request.Text, message));
        if (!turn.Sent) return;
        if (turn.Error == null && conversation.ThreadId == null)
        {
            var title = CodexThreads.Title((await CallAsync("thread/read", new { threadId, includeTurns = false })).Prop("thread"));
            if (title.Length > 0) ConversationTitleChanged?.Invoke(request.SessionId, title);
        }
        ResponseFinished?.Invoke(turn.Error == null, turn.Error ?? "");
    }

    private sealed record TurnResult(bool Sent, string? Error);

    /// <summary>Queues a message and follows its reply, in Codex Desktop or in LiveAI's own app server.</summary>
    private async Task<TurnResult> RunTurnAsync(string threadId, string text, IReadOnlyList<byte[]> pictures,
        CancellationToken token, bool publish, Action? sent = null, Action<string>? notSent = null)
    {
        using var images = new CodexImageFiles();
        var clientId = Guid.NewGuid().ToString();
        string? submission;
        int before;
        try
        {
            await images.WriteAsync(pictures, token);
            var input = new List<object> { new { type = "text", text } };
            input.AddRange(images.Files.Select(path => (object)new { type = "localImage", path }));
            before = (await ReadTurnsAsync(threadId, token)).Count;
            var queued = await CallAsync("thread/queue/add", new { threadId, clientUserMessageId = clientId, input }, token);
            submission = queued.Prop("queuedSubmission").Str("id");
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            var message = ErrorText(error);
            notSent?.Invoke(message);
            return new TurnResult(false, message);
        }
        catch (OperationCanceledException)
        {
            notSent?.Invoke("Stopped");
            return new TurnResult(false, "Stopped");
        }
        sent?.Invoke();
        _publishing = publish;
        if (publish) ResponseChanged?.Invoke("Waiting for Codex…", "");
        try
        {
            var deadline = DateTime.UtcNow + PickupWait;
            var openElsewhere = false;
            var giveUp = DateTime.UtcNow + ReplyTimeout;
            while (true)
            {
                if (DateTime.UtcNow >= giveUp) return new TurnResult(true, "The Codex reply timed out.");
                var turns = await ReadTurnsAsync(threadId, token);
                if (CodexThreads.FindTurn(turns, clientId, text, before) is { } found)
                    return await FollowTurnAsync(threadId, clientId, text, before, found, token);
                var waiting = await QueuedAsync(threadId, submission, token);
                var running = turns.Count > 0 && CodexThreads.IsRunning(turns[^1]);
                if (!waiting && !running)
                {
                    // Picked up elsewhere but not saved yet.
                    await Task.Delay(PollInterval, token);
                    continue;
                }
                if (waiting && !running && !openElsewhere && DateTime.UtcNow >= deadline)
                {
                    // No app seems to have this chat open. Run it here.
                    try
                    {
                        if (await StartHereAsync(threadId, submission, token) is { } result) return result;
                    }
                    catch (CodexAppServerException error) when (error.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase))
                    {
                        // Codex Desktop has the chat open and runs the queue itself, sometimes after a while.
                        openElsewhere = true;
                        if (publish) ResponseChanged?.Invoke("Waiting for Codex Desktop…", "");
                    }
                    continue;
                }
                await Task.Delay(PollInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            await StopAsync(threadId, submission);
            return new TurnResult(true, "Stopped");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TurnResult(true, ErrorText(error));
        }
    }

    private async Task<List<JsonElement>> ReadTurnsAsync(string threadId, CancellationToken token) =>
        (await ReadThreadAsync(threadId, token)).Items("turns").ToList();

    /// <summary>Reads a thread with its turns. A chat without a sent message has no saved turns yet,
    /// and the app server refuses to list them, so it is read without turns.</summary>
    private async Task<JsonElement> ReadThreadAsync(string threadId, CancellationToken token)
    {
        try { return (await CallAsync("thread/read", new { threadId, includeTurns = true }, token)).Prop("thread"); }
        catch (CodexAppServerException error) when (error.Refused && NoSavedTurns(error))
        {
            return (await CallAsync("thread/read", new { threadId, includeTurns = false }, token)).Prop("thread");
        }
    }

    private static bool NoSavedTurns(CodexAppServerException error) =>
        error.Message.Contains("list_turns", StringComparison.OrdinalIgnoreCase)
        || error.Message.Contains("not materialized", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> QueuedAsync(string threadId, string? submission, CancellationToken token)
    {
        var list = await CallAsync("thread/queue/list", new { threadId }, token);
        return list.Items("data").Any(s => s.Str("id") == submission);
    }

    private async Task<TurnResult?> StartHereAsync(string threadId, string? submission, CancellationToken token)
    {
        object resume = _model.Length > 0 ? new { threadId, model = _model } : new { threadId };
        await CallAsync("thread/resume", resume, token);
        while (_events.Reader.TryRead(out _)) { }
        try { await CallAsync("thread/queue/start", new { threadId, queuedSubmissionId = submission }, token); }
        catch (CodexAppServerException)
        {
            // Another app took the message first.
            return null;
        }
        string? turnId = null;
        var replies = new Dictionary<string, string>();
        var order = new List<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReplyTimeout);
        try
        {
            await foreach (var (method, data) in _events.Reader.ReadAllAsync(timeout.Token))
            {
                if (data.Str("threadId") != threadId) continue;
                switch (method)
                {
                    case "turn/started":
                        turnId ??= data.Prop("turn").Str("id");
                        _ownTurn = (threadId, turnId);
                        break;
                    case "item/agentMessage/delta":
                        var item = data.Str("itemId");
                        if (!replies.ContainsKey(item)) order.Add(item);
                        replies[item] = replies.GetValueOrDefault(item, "") + data.Str("delta");
                        Publish(string.Join("\n\n", order.Select(id => replies[id])));
                        break;
                    case "item/completed" when data.Prop("item").Str("type") == "agentMessage":
                        var done = data.Prop("item");
                        if (!replies.ContainsKey(done.Str("id"))) order.Add(done.Str("id"));
                        replies[done.Str("id")] = done.Str("text");
                        Publish(string.Join("\n\n", order.Select(id => replies[id])));
                        break;
                    case "turn/completed":
                        _ownTurn = null;
                        return new TurnResult(true, CodexThreads.TurnError(data.Prop("turn")));
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new TurnResult(true, "The Codex reply timed out.");
        }
        return new TurnResult(true, Unavailable);
    }

    private (string ThreadId, string TurnId)? _ownTurn;
    private bool _publishing;

    private async Task<TurnResult> FollowTurnAsync(string threadId, string clientId, string text, int before,
        JsonElement turn, CancellationToken token)
    {
        var shown = "";
        var deadline = DateTime.UtcNow + ReplyTimeout;
        while (true)
        {
            var reply = CodexThreads.ReplyText(turn);
            if (reply != shown)
            {
                shown = reply;
                Publish(reply);
            }
            if (!CodexThreads.IsRunning(turn)) return new TurnResult(true, CodexThreads.TurnError(turn));
            if (DateTime.UtcNow >= deadline) return new TurnResult(true, "The Codex reply timed out.");
            await Task.Delay(PollInterval, token);
            turn = CodexThreads.FindTurn(await ReadTurnsAsync(threadId, token), clientId, text, before) ?? turn;
        }
    }

    private void Publish(string markdown)
    {
        if (!_publishing || markdown.Length == 0) return;
        var reply = CodexReply.Format(new ChatMessage("assistant", markdown));
        ResponseChanged?.Invoke("", reply.Text);
        ResponseHtmlChanged?.Invoke(reply.Html, []);
    }

    private async Task StopAsync(string threadId, string? submission)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_ownTurn is { } own && own.ThreadId == threadId)
                await CallAsync("turn/interrupt", new { threadId, turnId = own.TurnId }, limit.Token);
            else if (submission != null)
                // Only a message that has not started can be withdrawn. Codex Desktop finishes one it started.
                await CallAsync("thread/queue/delete", new { threadId, queuedSubmissionId = submission }, limit.Token);
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException)
        {
            Log.Warning($"Could not stop the Codex turn ({error.GetType().Name}).");
        }
        finally { _ownTurn = null; }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        if (_worker != null)
        {
            try { await _worker; }
            catch (OperationCanceledException) { }
        }
        await DropServerAsync();
        _shutdown.Dispose();
    }
}

/// <summary>Reads app-server thread JSON.</summary>
internal static class CodexThreads
{
    public static string Title(JsonElement thread)
    {
        var name = thread.Str("name");
        if (name.Length > 0) return name;
        var preview = thread.Str("preview").ReplaceLineEndings(" ").Trim();
        return preview.Length > 60 ? preview[..57] + "…" : preview;
    }

    public static ChatProject? Project(JsonElement thread)
    {
        var cwd = thread.Str("cwd");
        if (cwd.Length == 0) return null;
        var name = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        return new ChatProject(cwd, name.Length > 0 ? name : cwd, "Codex");
    }

    /// <summary>One project per workspace folder, most recently used first.</summary>
    public static IReadOnlyList<ChatProject> Projects(IEnumerable<JsonElement> threads) =>
        threads.Select(Project).OfType<ChatProject>()
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();

    public static List<ChatMessage> History(JsonElement thread, int turns = 10)
    {
        var messages = new List<ChatMessage>();
        foreach (var turn in thread.Items("turns").TakeLast(turns))
        {
            foreach (var item in turn.Items("items"))
            {
                if (item.Str("type") != "userMessage") continue;
                var text = UserText(item);
                if (text.Length > 0) messages.Add(new ChatMessage("user", text));
            }
            var reply = ReplyText(turn);
            if (reply.Length > 0) messages.Add(new ChatMessage("assistant", reply));
        }
        return messages;
    }

    public static string UserText(JsonElement item) =>
        string.Join("\n", item.Items("content").Where(c => c.Str("type") == "text").Select(c => c.Str("text"))).Trim();

    /// <summary>All of the turn's messages to the user, including progress notes.</summary>
    public static string ReplyText(JsonElement turn) =>
        string.Join("\n\n", turn.Items("items").Where(i => i.Str("type") == "agentMessage")
            .Select(i => i.Str("text").Trim()).Where(t => t.Length > 0));

    /// <summary>The turn that carries LiveAI's message: by its client ID, else a later turn with the same text.</summary>
    public static JsonElement? FindTurn(IReadOnlyList<JsonElement> turns, string clientId, string text, int before)
    {
        foreach (var turn in turns)
            if (turn.Items("items").Any(i => i.Str("type") == "userMessage" && i.Str("clientId") == clientId))
                return turn;
        var expected = text.ReplaceLineEndings("\n").Trim();
        for (int i = turns.Count - 1; i >= before && i >= 0; i--)
            if (turns[i].Items("items").Any(item => item.Str("type") == "userMessage" &&
                    UserText(item).ReplaceLineEndings("\n") == expected))
                return turns[i];
        return null;
    }

    /// <summary>
    /// Whether the turn is still being answered. A turn that another app is running reads as
    /// "interrupted" without a completion time until it finishes.
    /// </summary>
    public static bool IsRunning(JsonElement turn) => turn.Str("status") switch
    {
        "inProgress" => true,
        "interrupted" => turn.Prop("completedAt").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined,
        _ => false
    };

    public static string? TurnError(JsonElement turn) => turn.Str("status") switch
    {
        "completed" => null,
        "interrupted" => "Stopped",
        _ => turn.Prop("error").Str("message", "Codex could not finish the reply.")
    };
}
