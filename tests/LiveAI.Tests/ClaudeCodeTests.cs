using System.Text.Json;
using System.Threading.Channels;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public sealed class ClaudeCodeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("LiveAI-ClaudeTests-");
    private string Desktop => Path.Combine(_root.FullName, "desktop");
    private ClaudeSessions Sessions => new(_root.FullName, [Desktop]);
    private static string Uuid() => Guid.NewGuid().ToString();

    private (string Id, string File, string Cwd) Create(string folder, string title, bool archived = false)
    {
        var cwd = _root.CreateSubdirectory(folder).FullName;
        var id = Uuid();
        var file = Path.Combine(_root.CreateSubdirectory($"projects/{folder}").FullName, id + ".jsonl");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            type = "user", cwd, sessionId = id, uuid = "first", message = new { content = "test prompt" }
        }) + "\n");
        if (title != "")
        {
            var desktop = Directory.CreateDirectory(Path.Combine(Desktop, "account", "profile"));
            File.WriteAllText(Path.Combine(desktop.FullName, Uuid() + ".json"), JsonSerializer.Serialize(new
            {
                cliSessionId = id, sessionId = Uuid(), title, cwd, isArchived = archived
            }));
        }
        return (id, file, cwd);
    }

    [Fact]
    public void DiscoversLocalCliAndDesktopChatsWithoutNestedAgentsOrArchivedChats()
    {
        var cli = Create("one", "");
        var desktop = Create("two", "Desktop name");
        Create("two", "Archived", archived: true);
        var sub = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(cli.File)!, "subagents"));
        File.Copy(cli.File, Path.Combine(sub.FullName, Uuid() + ".jsonl"));
        var list = Sessions.List(default);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, s => s.Id == cli.Id && s.Title == "test prompt" && s.Project.Id == cli.Cwd);
        Assert.Contains(list, s => s.Id == desktop.Id && s.Title == "Desktop name" && s.Project.Id == desktop.Cwd);
    }

    [Fact]
    public void CliTitlesAndPromptPreviewsSkipSetupInstructions()
    {
        var cli = Create("one", "");
        var prompts = new PromptHistory(Path.Combine(_root.FullName, "test-prompts.json"));
        prompts.Remember(cli.Id, "test prompt", "Default");
        var sessions = new ClaudeSessions(_root.FullName, [], prompts);
        void Add(object row) => File.AppendAllText(cli.File, JsonSerializer.Serialize(row) + "\n");
        Add(new { type = "user", sessionId = cli.Id, message = new { content = "actual question" } });
        Assert.Equal("actual question", Assert.Single(sessions.List(default)).Title);
        Add(new { type = "custom-title", sessionId = cli.Id, customTitle = "renamed" });
        Assert.Equal("renamed", Assert.Single(sessions.List(default)).Title);
    }

    [Fact]
    public void HistoryUsesTheSelectedBranchAndOnlyVisibleMessages()
    {
        var session = Create("one", "test");
        void Add(string type, string uuid, string parentUuid, object content, bool isMeta = false) =>
            File.AppendAllText(session.File, JsonSerializer.Serialize(new
            {
                sessionId = session.Id, uuid, parentUuid, type, isMeta, message = new { content }
            }) + "\n");
        Add("assistant", "old", "first", "discarded");
        Add("assistant", "a", "first", "yes");
        Add("user", "b", "a", new[] { new { type = "text", text = "<system-reminder>private</system-reminder>" },
            new { type = "text", text = "question" } });
        Add("user", "c", "b", "metadata", true);
        Add("assistant", "d", "c", new[] { new { type = "thinking", text = "private" }, new { type = "text", text = "**answer**" } });
        File.AppendAllText(session.File, "{\"type\":");
        var history = ClaudeSessions.History(Assert.Single(Sessions.List(default)), default);
        Assert.Equal(["test prompt", "yes", "question", "answer"], history.Select(m => m.Text));
        Assert.Contains("<strong>answer</strong>", history[^1].Html);
    }

    [Fact]
    public void HiddenCommandUsesStdinAndTheExactProjectAndSession()
    {
        var id = Uuid();
        var info = ClaudeCli.Command("claude.exe", _root.FullName, id, resume: true);
        Assert.True(info.CreateNoWindow && !info.UseShellExecute);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.Equal(_root.FullName, info.WorkingDirectory);
        Assert.Equal(id, info.ArgumentList.Last());
        Assert.Contains("--resume", info.ArgumentList);
        Assert.DoesNotContain("--desktop", info.ArgumentList);
        Assert.DoesNotContain("--fork-session", info.ArgumentList);
        Assert.Contains("--session-id", ClaudeCli.Command("claude.exe", _root.FullName, id, false).ArgumentList);
        var input = ClaudeCli.Input(new("tab", "--desktop\n\"hello\" 世界", [[1, 2, 3]]));
        var parts = JsonSerializer.Deserialize<JsonElement>(input).Prop("message").Items("content").ToList();
        Assert.Equal("AQID", parts[0].Prop("source").Str("data"));
        Assert.Equal("--desktop\n\"hello\" 世界", parts[1].Str("text"));
    }

    [Fact]
    public void StreamsTextOnceAndRejectsAnUnexpectedSessionOrAnError()
    {
        var id = Uuid();
        var sent = 0;
        var text = new List<string>();
        var stream = new ClaudeStream(id, () => sent++, text.Add);
        void Delta(string type, string value) => stream.Accept(JsonSerializer.SerializeToElement(new
        {
            session_id = id, type = "stream_event", @event = new { delta = new { type, text = value } }
        }));
        Delta("thinking_delta", "hidden");
        Delta("text_delta", "Hi");
        Delta("text_delta", "!");
        stream.Accept(JsonSerializer.SerializeToElement(new { session_id = id, type = "result", subtype = "success", result = "Hi!" }));
        Assert.Equal(1, sent);
        Assert.Equal(["Hi", "Hi!"], text);
        Assert.True(stream.Finished);
        Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new { session_id = Uuid() })));
        Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new { is_error = true })));
    }

    [Fact]
    public async Task LiveAIProjectIsAvailableBeforeTheFirstClaudeSession()
    {
        var calls = new List<(string Folder, ChatRequest Request)>();
        await using var backend = new ClaudeCodeBackend(Sessions, () => "unused", (command, request, _, sent, update, _) =>
        {
            calls.Add((command.WorkingDirectory, request));
            sent();
            update("Ready.");
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var opened = Channel.CreateUnbounded<ChatSession>();
        var projects = Channel.CreateUnbounded<IReadOnlyList<ChatProject>>();
        var speech = new List<string>();
        backend.LocalVoiceUpdated += (text, _) => speech.Add(text);
        backend.SessionChanged += s => { if (s != null) opened.Writer.TryWrite(s); };
        backend.ProjectsLoaded += (_, list, _) => projects.Writer.TryWrite(list);
        backend.OpeningFailed += error => opened.Writer.TryComplete(new Exception(error));
        backend.Start();
        var first = await opened.Reader.ReadAsync(timeout.Token);
        backend.RequestProjects(first.Id);
        var project = Assert.Single(await projects.Reader.ReadAsync(timeout.Token));
        Assert.Equal("LiveAI", project.Name);
        Assert.Equal("Claude Code", project.Source);
        await using var codex = new CodexAppServerBackend();
        Assert.NotEqual(codex.LiveAIProject().Id, project.Id);
        var other = new ChatProject(Path.Combine(_root.FullName, "LiveAI"), "LiveAI", "Claude Code");
        Assert.Equal([project, other], backend.WithLiveAI([project with { Id = project.Id + Path.DirectorySeparatorChar }, other]));

        backend.SwitchProject(first.Id, project);
        var draft = await opened.Reader.ReadAsync(timeout.Token);
        Assert.Equal(project, draft.Project);
        Assert.True(Directory.Exists(project.Id));
        Assert.Empty(calls);
        backend.OpeningPrompt = new("none", "None", "");
        const string instructions = "Give one hint at a time. For now, reply Ready.";
        backend.OpenProjectChat(draft.Id, project, new("guide", "Game guide", instructions));
        var next = await opened.Reader.ReadAsync(timeout.Token);
        Assert.Equal("liveai-Game guide", next.Project!.Name);
        Assert.True(Directory.Exists(next.Project.Id));
        Assert.Empty(next.History!);
        // The CLI runs on the same worker as project requests.
        backend.RequestProjects(next.Id);
        await projects.Reader.ReadAsync(timeout.Token);
        var call = Assert.Single(calls);
        Assert.Equal(next.Project.Id, call.Folder);
        Assert.Equal(instructions, call.Request.Text);
        Assert.Empty(call.Request.Pictures);
        Assert.Empty(speech);
        Assert.True(backend.OpeningPrompt.IsNone);

        backend.OpeningPrompt = new("hints", "无剧透提示", "Give hints only.");
        backend.OpenChat(backend.ProviderId);
        var hints = await opened.Reader.ReadAsync(timeout.Token);
        Assert.Equal("liveai-无剧透提示", hints.Project!.Name);
        backend.RequestProjects(hints.Id);
        Assert.Equal(hints.Project, Assert.Single(await projects.Reader.ReadAsync(timeout.Token)));
        Assert.Equal(hints.Project.Id, calls.Last().Folder);
        Assert.Equal("Give hints only.", calls.Last().Request.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstClaudeQuestionCreatesThePromptProjectAndResumesTheSetupSession(bool pickProject)
    {
        var calls = new List<(string Id, string Cwd, string Text)>();
        await using var backend = new ClaudeCodeBackend(Sessions, () => "unused", (command, request, id, sent, update, _) =>
        {
            var cwd = command.WorkingDirectory;
            calls.Add((id, cwd, request.Text));
            var file = Path.Combine(_root.CreateSubdirectory("projects/test").FullName, id + ".jsonl");
            File.AppendAllText(file, JsonSerializer.Serialize(new
            {
                type = "user", cwd, sessionId = id, uuid = Uuid(), message = new { content = request.Text }
            }) + "\n");
            sent();
            update(calls.Count == 1 ? "Ready." : "Answer.");
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var sessions = Channel.CreateUnbounded<ChatSession>();
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        backend.SessionChanged += s => { if (s != null) sessions.Writer.TryWrite(s); };
        backend.SendFinished += (ok, _, error) => { if (!ok) done.TrySetResult(error); };
        backend.ResponseFinished += (_, error) => done.TrySetResult(error);
        backend.ResponseChanged += (_, reply) => replies.Add(reply);
        backend.Start();
        var draft = await sessions.Reader.ReadAsync(timeout.Token);
        backend.OpeningPrompt = new("a", "Coach", "Give hints.");
        if (pickProject)
        {
            backend.SwitchProject(draft.Id, backend.LiveAIProject());
            draft = await sessions.Reader.ReadAsync(timeout.Token);
            Assert.Empty(calls);
        }
        backend.RequestSend(new(draft.Id, "Question?", []));
        Assert.Equal("", await done.Task.WaitAsync(timeout.Token));
        var started = pickProject ? draft : await sessions.Reader.ReadAsync(timeout.Token);
        Assert.Equal(draft.Id, started.Id);
        Assert.Equal("liveai-Coach", started.Project!.Name);
        Assert.Equal(["Give hints.", "Question?"], calls.Select(c => c.Text));
        Assert.All(calls, call => Assert.Equal(started.Project.Id, call.Cwd));
        Assert.Equal(calls[0].Id, calls[1].Id);
        Assert.Equal(["Answer."], replies);
    }

    [Fact]
    public async Task PromptNamesStayWithinTheManagedDirectory()
    {
        await using var backend = new ClaudeCodeBackend();
        var root = Path.GetDirectoryName(backend.LiveAIProject().Id);
        var first = backend.LiveAIProject(new("a", "../Hints", "One"));
        var second = backend.LiveAIProject(new("b", "..:Hints", "Two"));
        var longName = backend.LiveAIProject(new("c", new string('x', 300), "Three"));
        Assert.NotEqual(first.Id, second.Id);
        foreach (var project in new[] { first, second, longName })
        {
            Assert.True(LocalProjects.IsManaged(project));
            Assert.Equal(root, Path.GetDirectoryName(Path.GetFullPath(project.Id)));
            Assert.StartsWith("liveai-", project.Name);
            Assert.True(project.Name.Length < 100);
        }
    }

    [Fact]
    public async Task RestoresAndSwitchesByIdAndRejectsStaleOrBusySendsWithoutStartingClaude()
    {
        var one = Create("one", "one");
        var two = Create("two", "two");
        var settings = new AppSettings { DefaultProvider = ClaudeCodeBackend.Id, ClaudeCodeChat = one.Id, CodexChat = "separate" };
        settings.Normalize();
        Assert.Equal(ClaudeCodeBackend.Id, settings.DefaultProvider);
        Assert.Equal("separate", settings.CodexChat);
        await using var backend = new ClaudeCodeBackend(Sessions, () => "unused") { RestoreChat = settings.ClaudeCodeChat };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var opened = Channel.CreateUnbounded<ChatSession>();
        var sends = Channel.CreateUnbounded<string>();
        backend.SessionChanged += s => { if (s != null) opened.Writer.TryWrite(s); };
        backend.SendFinished += (_, _, error) => sends.Writer.TryWrite(error);
        backend.Start();
        var first = await opened.Reader.ReadAsync(token);
        Assert.Equal(one.Cwd, first.Project!.Id);
        backend.SwitchProject(first.Id, new ChatProject(two.Cwd, "two", "Claude Code"));
        var second = await opened.Reader.ReadAsync(token);
        Assert.Equal("two", second.Title);
        backend.RequestSend(new(first.Id, "test", []));
        Assert.Contains("changed", await sends.Reader.ReadAsync(token));
        var state = new { pid = Environment.ProcessId, sessionId = two.Id, status = "busy" };
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory("sessions").FullName, "pid.json"), JsonSerializer.Serialize(state));
        Assert.False(Sessions.Busy(one.Id));
        Assert.True(Sessions.Busy(two.Id));
        backend.RequestSend(new(second.Id, "test", []));
        Assert.Equal(ClaudeCodeBackend.Busy, await sends.Reader.ReadAsync(token));
        backend.OpenProjectChat(second.Id, second.Project!);
        var draft = await opened.Reader.ReadAsync(token);
        Assert.Equal(two.Cwd, draft.Project!.Id);
        Assert.Empty(draft.History!);
        Assert.NotEqual(second.Id, draft.Id);
        backend.SwitchProject(draft.Id, null);
        var cleared = await opened.Reader.ReadAsync(token);
        Assert.NotEqual(draft.Id, cleared.Id);
        Assert.Null(cleared.Project);
        Assert.Empty(cleared.History!);
        backend.RequestReconnect();
        Assert.Null((await opened.Reader.ReadAsync(token)).Project);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
