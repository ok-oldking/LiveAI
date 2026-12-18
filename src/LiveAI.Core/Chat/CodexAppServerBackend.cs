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
public sealed class CodexAppServerBackend : ILocalChatBackend, IModelPicker
{
    public const string Id = "codex-app";
    public string ProviderId => Id;
    private const string Source = "Codex";
    private const string Busy = "Finish the current Codex reply first.";
    private const string Unavailable = "Could not reach the Codex app server.";
    // Desktop gets first pickup. An active writer still prevents a local resume after this window.
    internal static TimeSpan PickupWait = TimeSpan.FromSeconds(2);
    internal static TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);
    internal static TimeSpan ReplyTimeout = TimeSpan.FromMinutes(20);

    private readonly Func<CancellationToken, Task<ICodexAppServer>> _connect;
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly Channel<(string Method, JsonElement Params)> _events = Channel.CreateUnbounded<(string, JsonElement)>();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly PromptHistory _prompts = new(Path.Combine(AppPaths.ConfigDirectory, "codex-prompts.json"));
    private Task? _worker;
    private ICodexAppServer? _server;
    private bool _legacyHistory;
    private CancellationTokenSource? _turn;
    private volatile string? _sessionId;
    private Conversation? _current;
    private string _model = "";

    /// <summary>A saved chat, or a draft that becomes one when the first message is sent.</summary>
    private sealed record Conversation(string? ThreadId, string Title, ChatProject? Project, bool UsePromptOnSend = false);

    public CodexAppServerBackend() : this(async token => await CodexAppServer.StartAsync(token)) { }

    internal CodexAppServerBackend(Func<CancellationToken, Task<ICodexAppServer>> connect) => _connect = connect;

    public ChatPrompt? OpeningPrompt { get; set; }
    /// <summary>The chat (thread ID) to open at start, such as the one open when LiveAI last closed.</summary>
    public string RestoreChat { get; set; } = "";
    /// <summary>A saved chat was opened or created; the thread ID to reopen next time.</summary>
    public event Action<string>? ChatOpened;
    public event Action<string, bool>? LocalVoiceUpdated;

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
        _legacyHistory = false;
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

    private void ClearSession()
    {
        _sessionId = null;
        SessionChanged?.Invoke(null);
    }

    /// <summary>Reconnects to the open chat; at start, to <see cref="RestoreChat"/>. Falls back to the latest chat.</summary>
    public void RequestReconnect() => Enqueue(async () =>
    {
        var reopen = _current;
        ClearSession();
        ConnectionChanged?.Invoke(false);
        await DropServerAsync();
        if (reopen is { ThreadId: null, Project: not null })
        {
            Connect(reopen, []);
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
        else Connect(new Conversation(null, "", null, UsePromptOnSend: true), []);
    });

    public void OpenChat(string providerId)
    {
        var prompt = OpeningPrompt;
        Enqueue(() => StartChatAsync(LocalProjects.HasInstructions(prompt) ? null : _current?.Project, prompt));
    }

    public void OpenProjectChat(string sessionId, ChatProject project) => OpenProjectChat(sessionId, project, OpeningPrompt);

    public void OpenProjectChat(string sessionId, ChatProject project, ChatPrompt? openingPrompt) => Enqueue(() =>
        sessionId == _sessionId ? StartChatAsync(project, openingPrompt) : Task.CompletedTask);

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
        sessionId == _sessionId ? OpenThreadAsync(chat.Target) : Task.CompletedTask);

    /// <summary>Opens the project's latest chat, or an empty draft. Nothing is sent.</summary>
    public void SwitchProject(string sessionId, ChatProject project) => Enqueue(async () =>
    {
        if (sessionId != _sessionId) return;
        LocalProjects.EnsureWorkspace(project);
        var latest = (await ListThreadsAsync(project.Id, 1)).FirstOrDefault();
        if (latest.ValueKind == JsonValueKind.Object) await OpenThreadAsync(latest.Str("id"));
        else Connect(new Conversation(null, "", project, UsePromptOnSend: true), []);
    });

    private async Task StartChatAsync(ChatProject? project, ChatPrompt? openingPrompt)
    {
        project = this.ForNewChat(project, openingPrompt);
        if (!LocalProjects.HasInstructions(openingPrompt))
        {
            Connect(new Conversation(null, "", project), []);
            return;
        }
        ClearSession();
        var threadId = await CreateThreadAsync(project, openingPrompt, _shutdown.Token);
        await OpenThreadAsync(threadId);
    }

    private async Task OpenThreadAsync(string threadId)
    {
        var thread = (await CallAsync("thread/read", new { threadId, includeTurns = false })).Prop("thread");
        var turns = await ReadTurnsAsync(threadId, _shutdown.Token, "full", limit: 10);
        var history = _prompts.VisibleHistory(threadId, CodexThreads.History(turns.AsEnumerable().Reverse()));
        if (thread.Str("model") is { Length: > 0 } model) _model = model;
        Connect(new Conversation(threadId, CodexThreads.Title(thread), CodexThreads.Project(thread)),
            history.Select(CodexReply.Format).ToList());
        ChatOpened?.Invoke(threadId);
    }

    private void Connect(Conversation conversation, IReadOnlyList<ChatMessage> history)
    {
        // Direct navigation keeps the old chat until the replacement is ready.
        if (_sessionId != null) ClearSession();
        _current = conversation;
        var session = Guid.NewGuid().ToString("N");
        _sessionId = session;
        var label = conversation.Project is { } project ? $"Codex · {project.Name}" : "Codex";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, history, label, conversation.Title, conversation.Project));
        ModelStateChanged?.Invoke(session, new ModelPickerState([], _model));
    }

    private async Task<string> CreateThreadAsync(ChatProject project, ChatPrompt? prompt, CancellationToken token)
    {
        var parameters = new Dictionary<string, string> { ["cwd"] = project.Id };
        if (_model.Length > 0) parameters["model"] = _model;
        if (LocalProjects.IsManaged(project))
        {
            try
            {
                // The app server reuses the native project for the same key, including after a restart.
                var created = await CallAsync("project/create", new
                {
                    idempotencyKey = "liveai-" + LocalProjects.Fingerprint(project.Id.ToUpperInvariant()),
                    name = project.Name,
                    roots = new[] { new { path = project.Id } },
                    metadata = new { source = "liveai" }
                }, token);
                if (created.Prop("project").Str("id") is not { Length: > 0 } projectId) throw new ChatError(Unavailable);
                parameters["projectId"] = projectId;
            }
            catch (CodexAppServerException e) when (e.Refused && (e.Code == -32601 ||
                e.Message.Contains("unknown variant", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase)))
            {
                Log.Info("Codex lacks project/create. Using the local project folder.");
            }
        }
        var thread = (await CallAsync("thread/start", parameters, token)).Prop("thread");
        if (thread.Str("id") is not { Length: > 0 } id) throw new ChatError(Unavailable);
        if (LocalProjects.HasInstructions(prompt))
        {
            StatusChanged?.Invoke("Sending the opening prompt…");
            var turn = await RunTurnAsync(id, prompt.Text, [], token, publish: false);
            if (turn.Error != null) throw new ChatError(turn.Error);
            _prompts.Remember(id, prompt.Text, prompt.Name);
        }
        return id;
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
            var projects = CodexThreads.Projects(await ListThreadsAsync(null, 200));
            ProjectsLoaded?.Invoke(sessionId, this.WithLiveAI(projects), "");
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
                return new RecentChat(CodexThreads.Title(thread), thread.Str("id"), _prompts.Names(thread.Str("id")),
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
                TurnResult result;
                try { result = await SendAsync(request, turn.Token); }
                catch (OperationCanceledException) when (turn.IsCancellationRequested)
                {
                    result = new TurnResult(false, "Stopped");
                }
                finally
                {
                    lock (_gate) _turn = null;
                    turn.Dispose();
                }
                // A completion handler may immediately submit a follow-up.
                if (result.Sent) ResponseFinished?.Invoke(result.Error == null, result.Error ?? "");
                else SendFinished?.Invoke(false, request.Text, result.Error ?? "");
            });
        }
    }

    public void RequestStopReply()
    {
        lock (_gate) _turn?.Cancel();
    }

    private async Task<TurnResult> SendAsync(ChatRequest request, CancellationToken token)
    {
        if (request.SessionId != _sessionId || _current is not { } conversation)
            return new TurnResult(false, "The chat changed. Check the conversation before retrying.");
        string threadId;
        try
        {
            if (conversation.ThreadId != null) threadId = conversation.ThreadId;
            else
            {
                // With no saved chats the user can ask directly, without choosing a folder first.
                var prompt = conversation.UsePromptOnSend ? this.PromptForDraft(conversation.Project) : null;
                var project = conversation.Project ?? this.ForNewChat(null, prompt);
                threadId = await CreateThreadAsync(project, prompt, token);
                _current = conversation with { ThreadId = threadId, Project = project };
                if (conversation.Project == null)
                    SessionChanged?.Invoke(new ChatSession(request.SessionId, Id, [], $"Codex · {project.Name}", Project: project));
                ChatOpened?.Invoke(threadId);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TurnResult(false, ErrorText(error));
        }
        var turn = await RunTurnAsync(threadId, request.Text, request.Pictures, token, publish: true,
            sent: () => SendFinished?.Invoke(true, request.Text, ""));
        if (!turn.Sent) return turn;
        if (turn.Error == null) _reply?.Finish();
        _reply = null;
        if (turn.Error == null && conversation.ThreadId == null)
        {
            try
            {
                var title = CodexThreads.Title((await CallAsync("thread/read", new { threadId, includeTurns = false })).Prop("thread"));
                if (title.Length > 0) ConversationTitleChanged?.Invoke(request.SessionId, title);
            }
            catch (CodexAppServerException) { Log.Warning("Could not refresh the new Codex chat title."); }
        }
        return turn;
    }

    private sealed record TurnResult(bool Sent, string? Error);

    /// <summary>Queues a message and follows its reply, in Codex Desktop or in LiveAI's own app server.</summary>
    private async Task<TurnResult> RunTurnAsync(string threadId, string text, IReadOnlyList<byte[]> pictures,
        CancellationToken token, bool publish, Action? sent = null)
    {
        using var images = new CodexImageFiles();
        var clientId = Guid.NewGuid().ToString();
        string? submission;
        string before;
        try
        {
            await images.WriteAsync(pictures, token);
            var input = new List<object> { new { type = "text", text } };
            input.AddRange(images.Files.Select(path => (object)new { type = "localImage", path }));
            before = (await ReadTurnsAsync(threadId, token)).FirstOrDefault().Str("id");
            // Adding or resuming can start this submission before either RPC returns.
            while (_events.Reader.TryRead(out _)) { }
            var queued = await CallAsync("thread/queue/add", new { threadId, clientUserMessageId = clientId, input }, token);
            submission = queued.Prop("queuedSubmission").Str("id");
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return new TurnResult(false, ErrorText(error));
        }
        catch (OperationCanceledException)
        {
            return new TurnResult(false, "Stopped");
        }
        sent?.Invoke();
        _reply = publish ? new CodexReply(LocalVoiceUpdated) : null;
        if (publish) ResponseChanged?.Invoke("Waiting for Codex…", "");
        try
        {
            // The server that created or resumed the chat can consume its own queue immediately.
            var deadline = DateTime.UtcNow + PickupWait;
            try
            {
                var loaded = await CallAsync("thread/loaded/list", new { }, token);
                if (loaded.Items("data").Any(id => id.GetString() == threadId)) deadline = DateTime.UtcNow;
            }
            catch (CodexAppServerException error) when (error.Refused) { /* Keep the Desktop pickup window. */ }
            var openElsewhere = false;
            var giveUp = DateTime.UtcNow + ReplyTimeout;
            while (true)
            {
                if (DateTime.UtcNow >= giveUp) return new TurnResult(true, "The Codex reply timed out.");
                var turns = await ReadTurnsAsync(threadId, token, throughId: before);
                var latest = turns.FirstOrDefault();
                if (latest.Str("id").Length > 0 && latest.Str("id") != before)
                {
                    // Only fetch message content for new turns. A previous prompt may have identical text.
                    var count = turns.TakeWhile(t => t.Str("id") != before).Count();
                    var recent = _legacyHistory ? turns : await ReadTurnsAsync(threadId, token, "summary", limit: count);
                    if (CodexThreads.FindTurn(recent, clientId, text, before) is { } found)
                        return await FollowTurnAsync(threadId, found, token);
                    // Advance past unrelated submissions, but retry a turn whose input has not been saved.
                    if (recent.Count == count && recent.All(t => t.Items("items").Any(i => i.Str("type") == "userMessage")))
                        before = recent[0].Str("id");
                }
                if (!openElsewhere && !CodexThreads.IsRunning(latest) && DateTime.UtcNow >= deadline
                    && await QueuedAsync(threadId, submission, token))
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
                }
                await Task.Delay(_legacyHistory ? PollInterval * 2 : PollInterval, token);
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

    /// <summary>Newest first. Poll just the turn IDs and status, even in chats with large screenshots.</summary>
    private async Task<List<JsonElement>> ReadTurnsAsync(string threadId, CancellationToken token,
        string itemsView = "notLoaded", int limit = 1, string throughId = "")
    {
        if (!_legacyHistory)
        {
            try
            {
                var turns = new List<JsonElement>();
                string? cursor = null;
                do
                {
                    var page = await CallAsync("thread/turns/list", new
                    {
                        threadId, itemsView, limit, sortDirection = "desc", cursor
                    }, token);
                    turns.AddRange(page.Items("data"));
                    if (throughId.Length == 0 || turns.Any(t => t.Str("id") == throughId)) break;
                    cursor = page.Str("nextCursor");
                    limit = 16;
                } while (cursor.Length > 0);
                return turns;
            }
            catch (CodexAppServerException error) when (error.Refused && NoSavedTurns(error)) { return []; }
            catch (CodexAppServerException error) when (error.Refused) { _legacyHistory = true; }
        }
        try
        {
            var result = await CallAsync("thread/read", new { threadId, includeTurns = true }, token);
            var all = result.Prop("thread").Items("turns").Reverse();
            return (throughId.Length == 0 ? all.Take(limit) : all).ToList();
        }
        catch (CodexAppServerException error) when (error.Refused && NoSavedTurns(error)) { return []; }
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
        object resume = _model.Length > 0
            ? new { threadId, model = _model, excludeTurns = true }
            : new { threadId, excludeTurns = true };
        await CallAsync("thread/resume", resume, token);
        JsonElement started;
        try { started = await CallAsync("thread/queue/start", new { threadId, queuedSubmissionId = submission }, token); }
        catch (CodexAppServerException error) when (error.Refused)
        {
            // Either this server or Desktop already consumed the queue. Match the saved turn.
            return null;
        }
        return await StreamTurnAsync(threadId, started.Prop("turn").Str("id"), token);
    }

    private async Task<TurnResult> StreamTurnAsync(string threadId, string turnId, CancellationToken token)
    {
        if (turnId.Length > 0) _ownTurn = (threadId, turnId);
        var replies = new Dictionary<string, string>();
        var completed = new HashSet<string>();
        var order = new List<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReplyTimeout);
        try
        {
            await foreach (var (method, data) in _events.Reader.ReadAllAsync(timeout.Token))
            {
                if (data.Str("threadId") != threadId) continue;
                var eventTurn = data.Str("turnId", data.Prop("turn").Str("id"));
                if (turnId.Length > 0 && eventTurn.Length > 0 && eventTurn != turnId) continue;
                switch (method)
                {
                    case "turn/started":
                        turnId = eventTurn;
                        _ownTurn = (threadId, turnId);
                        break;
                    case "item/agentMessage/delta":
                        var item = data.Str("itemId");
                        if (completed.Contains(item)) break;
                        if (!replies.ContainsKey(item)) order.Add(item);
                        replies[item] = replies.GetValueOrDefault(item, "") + data.Str("delta");
                        Publish(string.Join("\n\n", order.Select(id => replies[id])), streaming: true);
                        break;
                    case "item/completed" when data.Prop("item").Str("type") == "agentMessage":
                        var done = data.Prop("item");
                        if (!completed.Add(done.Str("id"))) break;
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
            _ownTurn = null;
            return new TurnResult(true, "The Codex reply timed out.");
        }
        return new TurnResult(true, Unavailable);
    }

    private (string ThreadId, string TurnId)? _ownTurn;
    private CodexReply? _reply;

    // Summaries omit commentary. Read persisted items once, then ask only for additions.
    private async Task<string> AppendRepliesAsync(string threadId, string turnId, string lastItem,
        Dictionary<string, string> replies, CancellationToken token)
    {
        object? cursor = lastItem.Length == 0 ? null : new { type = "item", itemId = lastItem };
        do
        {
            var page = await CallAsync("thread/items/list", new { threadId, turnId, cursor, sortDirection = "asc" }, token);
            foreach (var entry in page.Items("data"))
            {
                var item = entry.Prop("item");
                lastItem = item.Str("id");
                if (item.Str("type") == "agentMessage" && item.Str("text").Trim() is { Length: > 0 } text)
                    replies[lastItem] = text;
            }
            cursor = page.Str("nextCursor") is { Length: > 0 } next ? next : null;
        } while (cursor != null);
        return lastItem;
    }

    private async Task<TurnResult> FollowTurnAsync(string threadId, JsonElement turn, CancellationToken token)
    {
        var turnId = turn.Str("id");
        var replies = new Dictionary<string, string>();
        // Skip the prompt and its images, already received in the summary.
        var lastItem = turn.Items("items").FirstOrDefault(i => i.Str("type") == "userMessage").Str("id");
        var useItems = !_legacyHistory;
        var shown = "";
        var deadline = DateTime.UtcNow + ReplyTimeout;
        while (true)
        {
            // A locally auto-started turn also appears in history. Its notifications carry
            // live text well before the first agent message is persisted.
            while (_events.Reader.TryRead(out var notification))
                if (notification.Method == "turn/started" && notification.Params.Str("threadId") == threadId
                    && notification.Params.Prop("turn").Str("id") == turnId)
                    return await StreamTurnAsync(threadId, turnId, token);

            if (useItems)
            {
                try { lastItem = await AppendRepliesAsync(threadId, turnId, lastItem, replies, token); }
                catch (CodexAppServerException error) when (error.Refused)
                {
                    // Older servers may support turn pages but reject item anchors.
                    useItems = false;
                    var page = await ReadTurnsAsync(threadId, token, "full", throughId: turnId);
                    turn = page.FirstOrDefault(t => t.Str("id") == turnId, turn);
                }
            }
            var reply = useItems ? string.Join("\n\n", replies.Values) : CodexThreads.ReplyText(turn);
            if (reply != shown)
            {
                shown = reply;
                Publish(reply);
            }
            if (!CodexThreads.IsRunning(turn)) return new TurnResult(true, CodexThreads.TurnError(turn));
            if (DateTime.UtcNow >= deadline) return new TurnResult(true, "The Codex reply timed out.");
            await Task.Delay(useItems ? PollInterval : PollInterval * 2, token);
            var recent = await ReadTurnsAsync(threadId, token, useItems ? "notLoaded" : "full", throughId: turnId);
            turn = recent.FirstOrDefault(t => t.Str("id") == turnId, turn);
        }
    }

    private void Publish(string markdown, bool streaming = false)
    {
        if (_reply == null || markdown.Length == 0) return;
        var reply = _reply.Update(markdown, streaming);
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

    public static List<ChatMessage> History(IEnumerable<JsonElement> turns)
    {
        var messages = new List<ChatMessage>();
        foreach (var turn in turns)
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
    public static JsonElement? FindTurn(IReadOnlyList<JsonElement> turns, string clientId, string text, string before)
    {
        foreach (var turn in turns)
            if (turn.Items("items").Any(i => i.Str("type") == "userMessage" && i.Str("clientId") == clientId))
                return turn;
        var expected = text.ReplaceLineEndings("\n").Trim();
        foreach (var turn in turns.TakeWhile(t => t.Str("id") != before))
            if (turn.Items("items").Any(item => item.Str("type") == "userMessage" && item.Str("clientId").Length == 0 &&
                    UserText(item).ReplaceLineEndings("\n") == expected))
                return turn;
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
