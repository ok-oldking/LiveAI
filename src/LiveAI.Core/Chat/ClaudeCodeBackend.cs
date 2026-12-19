using System.Threading.Channels;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>Claude Code print mode shares local sessions with the Code tab without driving Desktop.</summary>
public sealed class ClaudeCodeBackend : ILocalChatBackend, IModelPicker
{
    public const string Id = "claude-code";
    public const string Busy = "Claude Code is busy in this chat. Wait for the reply to finish.";
    private const string Changed = "The chat changed. Check the conversation before retrying.";
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly ClaudeSessions _sessions;
    private readonly Func<string?> _find;
    internal delegate Task RunClaude(System.Diagnostics.ProcessStartInfo command, ChatRequest request, string id,
        Action sent, Action<string> update, CancellationToken token);
    private readonly RunClaude _run;
    private Task? _worker;
    private CancellationTokenSource? _turn;
    private string? _sessionId;
    private string? _conversation;
    private bool _needsTitle;
    private bool _usePromptOnSend;
    private string _model = "default";
    private static readonly ModelOption[] Models =
    [
        new("default", "Claude Code"), new("sonnet", "Sonnet"), new("opus", "Opus"), new("haiku", "Haiku")
    ];
    private ChatProject? _project;

    public ClaudeCodeBackend() : this(ClaudeSessions.Local(), ClaudeCli.Find) { }
    internal ClaudeCodeBackend(ClaudeSessions sessions, Func<string?> find, RunClaude? run = null) =>
        (_sessions, _find, _run) = (sessions, find, run ?? ClaudeCli.RunAsync);

    public string ProviderId => Id;
    public ChatPrompt? OpeningPrompt { get; set; }
    public string RestoreChat { get; set; } = "";
    public event Action<string>? ChatOpened;
    public event Action<string, bool>? LocalVoiceUpdated;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;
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

    public string DisplayName(string providerId) => "Claude Code";
    public Capability Capabilities(string providerId) => Capability.ImageUpload;
    public void Show() { } // Never activate Desktop.
    public void Start()
    {
        _worker ??= Task.Run(RunAsync);
        RequestReconnect();
    }

    private void Enqueue(Func<Task> work) => _queue.Writer.TryWrite(work);

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try { await work(); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception error) { OpeningFailed?.Invoke(ErrorText(error)); }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private static string ErrorText(Exception error)
    {
        if (error is ClaudeError) return error.Message;
        Log.Warning($"Claude Code request failed ({error.GetType().Name}).");
        return ClaudeCli.Failed;
    }

    private List<ClaudeSession> List() => _sessions.List(_shutdown.Token);

    public void RequestReconnect() => Enqueue(() =>
    {
        ConnectionChanged?.Invoke(false);
        StatusChanged?.Invoke("Connecting to Claude Code…");
        if (_find() == null) throw new ClaudeError(ClaudeCli.Missing);
        if (_sessionId != null && _conversation == null)
        {
            Open(null, _project);
            return Task.CompletedTask;
        }
        var sessions = List();
        var recent = sessions.FirstOrDefault(s => s.Id == (_conversation ?? RestoreChat)) ?? sessions.FirstOrDefault();
        Open(recent, recent?.Project);
        return Task.CompletedTask;
    });

    private void Open(ClaudeSession? chat, ChatProject? project)
    {
        var history = chat == null ? [] : ClaudeSessions.History(chat, _shutdown.Token);
        if (chat != null && _sessions.Prompts is { } prompts)
            history = prompts.VisibleHistory(chat.Id, history);
        _conversation = chat?.Id;
        _needsTitle = chat == null;
        _usePromptOnSend = chat == null;
        _project = project;
        _sessionId = Guid.NewGuid().ToString("N");
        var label = project == null ? "Claude Code" : $"Claude Code · {project.Name}";
        SessionChanged?.Invoke(null);
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(_sessionId, Id, history, label, chat?.Title, project));
        ModelStateChanged?.Invoke(_sessionId, new ModelPickerState(Models, _model));
        if (chat != null) ChatOpened?.Invoke(chat.Id);
    }

    public void RequestModelOptions(string sessionId) => Enqueue(() =>
    {
        if (_sessionId == sessionId) ModelStateChanged?.Invoke(sessionId, new ModelPickerState(Models, _model));
        return Task.CompletedTask;
    });

    public void RequestSelectModel(string sessionId, string modelId, string thinkingId) => Enqueue(() =>
    {
        if (_sessionId == sessionId && Models.Any(m => m.Id == modelId))
        {
            _model = modelId;
            ModelStateChanged?.Invoke(sessionId, new ModelPickerState(Models, _model));
            ModelSelected?.Invoke(true, "");
        }
        return Task.CompletedTask;
    });

    public void RequestProjects(string sessionId) => Enqueue(() =>
    {
        try
        {
            ProjectsLoaded?.Invoke(sessionId, this.WithLiveAI(List().Select(s => s.Project)), "");
        }
        catch (Exception e) { ProjectsLoaded?.Invoke(sessionId, [], ErrorText(e)); }
        return Task.CompletedTask;
    });

    public void RequestRecentChats(string sessionId, ChatProject? project = null) => Enqueue(() =>
    {
        try
        {
            var chats = List().Where(s => project == null || SameFolder(project, s.Project))
                .Select(s => new RecentChat(s.Title, s.Id, _sessions.Prompts?.Names(s.Id) ?? [], s.Id == _conversation,
                    $"Claude Code · {s.Project.Name}", Scope: s.Project)).ToList();
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "No recent chats" : "");
        }
        catch (Exception e) { RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(e)); }
        return Task.CompletedTask;
    });

    private static bool SameFolder(ChatProject a, ChatProject b) =>
        string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);

    public void SwitchProject(string sessionId, ChatProject? project) => Enqueue(() =>
    {
        if (sessionId != _sessionId) return Task.CompletedTask;
        if (project == null)
        {
            Open(null, null);
            return Task.CompletedTask;
        }
        LocalProjects.EnsureWorkspace(project);
        Open(List().FirstOrDefault(s => SameFolder(s.Project, project)), project);
        return Task.CompletedTask;
    });

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
    {
        if (_sessionId != sessionId) return Task.CompletedTask;
        var saved = List().FirstOrDefault(s => s.Id == chat.Target) ?? throw new ClaudeError(Changed);
        Open(saved, saved.Project);
        return Task.CompletedTask;
    });

    public void OpenChat(string providerId)
    {
        var prompt = OpeningPrompt;
        Enqueue(() => NewAsync(LocalProjects.HasInstructions(prompt) ? null : _project, prompt));
    }
    public void OpenProjectChat(string sessionId, ChatProject project) => OpenProjectChat(sessionId, project, OpeningPrompt);

    public void OpenProjectChat(string sessionId, ChatProject project, ChatPrompt? openingPrompt) => Enqueue(() =>
        sessionId == _sessionId ? NewAsync(project, openingPrompt) : Task.CompletedTask);

    private async Task NewAsync(ChatProject? project, ChatPrompt? openingPrompt)
    {
        project = this.ForNewChat(project, openingPrompt);
        Open(null, project);
        _usePromptOnSend = false;
        if (LocalProjects.HasInstructions(openingPrompt))
            await SendOpeningAsync(project, openingPrompt, _shutdown.Token);
    }

    private async Task SendOpeningAsync(ChatProject project, ChatPrompt prompt, CancellationToken token)
    {
        StatusChanged?.Invoke("Sending the opening prompt…");
        await RunMessageAsync(project, new ChatRequest(_sessionId!, prompt.Text, []), token);
        _sessions.Prompts?.Remember(_conversation!, prompt.Text, prompt.Name);
        StatusChanged?.Invoke($"Claude Code · {project.Name}");
    }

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
                using (turn) await SendAsync(request, turn.Token);
            });
        }
    }

    public void RequestStopReply()
    {
        lock (_gate) _turn?.Cancel();
    }

    private async Task SendAsync(ChatRequest request, CancellationToken token)
    {
        var sent = false;
        string? failure = null;
        try
        {
            if (request.SessionId != _sessionId) throw new ClaudeError(Changed);
            var prompt = _usePromptOnSend ? this.PromptForDraft(_project) : null;
            if (_project == null)
            {
                _project = this.ForNewChat(null, prompt);
                SessionChanged?.Invoke(new ChatSession(request.SessionId, Id, [], $"Claude Code · {_project.Name}", Project: _project));
            }
            if (_conversation == null && LocalProjects.HasInstructions(prompt)) await SendOpeningAsync(_project, prompt, token);
            _usePromptOnSend = false;
            await RunMessageAsync(_project, request, token, () =>
            {
                sent = true;
                SendFinished?.Invoke(true, request.Text, "");
            });
        }
        catch (OperationCanceledException) { failure = token.IsCancellationRequested ? "Stopped" : "The Claude Code reply timed out."; }
        catch (Exception error) { failure = ErrorText(error); }
        lock (_gate) _turn = null;
        if (!sent) SendFinished?.Invoke(false, request.Text, failure ?? ClaudeCli.Failed);
        else ResponseFinished?.Invoke(failure == null, failure ?? "");
    }

    private async Task RunMessageAsync(ChatProject project, ChatRequest request, CancellationToken token, Action? onSent = null)
    {
        var opening = onSent == null;
        if (!Directory.Exists(project.Id)) throw new ClaudeError("The Claude Code project folder is unavailable.");
        var id = _conversation ?? Guid.NewGuid().ToString();
        var resume = _conversation != null;
        if (resume)
        {
            if (!List().Any(s => s.Id == id && SameFolder(s.Project, project))) throw new ClaudeError(Changed);
            if (_sessions.Busy(id)) throw new ClaudeError(Busy);
        }
        var exe = _find() ?? throw new ClaudeError(ClaudeCli.Missing);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var command = ClaudeCli.Command(exe, project.Id, id, resume);
        var response = new CodexReply(LocalVoiceUpdated);
        if (_model != "default")
        {
            command.ArgumentList.Add("--model");
            command.ArgumentList.Add(_model);
        }
        await _run(command, request, id, () =>
        {
            // The first reply can be interrupted. Resume its session on the next send.
            if (!resume)
            {
                _conversation = id;
                ChatOpened?.Invoke(id);
            }
            onSent?.Invoke();
        }, text =>
        {
            if (opening) return;
            var reply = response.Update(text, streaming: true);
            ResponseChanged?.Invoke("", reply.Text);
            ResponseHtmlChanged?.Invoke(reply.Html, []);
        }, timeout.Token);
        if (!opening) response.Finish();
        if (!opening && _needsTitle)
        {
            _needsTitle = false;
            ConversationTitleChanged?.Invoke(request.SessionId, ClaudeSessions.Preview(request.Text));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        if (_worker != null) await _worker;
        _shutdown.Dispose();
    }
}
