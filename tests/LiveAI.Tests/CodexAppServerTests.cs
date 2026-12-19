using System.Collections.Concurrent;
using System.Text.Json;
using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public class CodexAppServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);
    private const string Folder = @"E:\projects\example";

    static CodexAppServerTests()
    {
        CodexAppServerBackend.PickupWait = TimeSpan.FromMilliseconds(150);
        CodexAppServerBackend.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void PrefersDesktopWithoutRequiringPathAndFallsBackWhenItIsMissing()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-codex-");
        try
        {
            var bundled = Path.Combine(folder.CreateSubdirectory("Desktop resources").FullName, "codex.exe");
            var native = Path.Combine(folder.FullName, "codex.exe");
            var shim = Path.Combine(folder.FullName, "codex.cmd");
            var path = $"\"{folder.FullName}\"";
            File.WriteAllText(bundled, "");
            File.WriteAllText(native, "");
            File.WriteAllText(shim, "");
            Assert.Equal(bundled, CodexAppServer.FindCli(bundled, ""));
            Assert.Equal(bundled, CodexAppServer.FindCli(bundled, path));
            File.Delete(bundled);
            Assert.Equal(native, CodexAppServer.FindCli(bundled, path));
            File.Delete(native);
            Assert.Equal(shim, CodexAppServer.FindCli(null, path));
            Assert.Null(CodexAppServer.FindCli(null, ""));
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Answers app-server requests from a handler and records every call.</summary>
    private sealed class Server(Func<string, JsonElement, object?> handle) : ICodexAppServer
    {
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Calls = new();
        public event Action<string, JsonElement>? Notified;
        public void Notify(string method, object parameters) => Notified?.Invoke(method, Json(parameters));
        public bool Called(string method) => Calls.Any(c => c.Method == method);

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = Json(parameters);
            Calls.Enqueue((method, data));
            var result = handle(method, data);
            if (method == "project/create" && result == null)
                result = new { project = new { id = "local-id", name = data.Str("name"), roots = data.Prop("roots") } };
            if (method == "thread/start" && result == null)
                result = new { thread = new { id = "t", projectId = data.Str("projectId") } };
            if (method == "thread/turns/list" && result == null)
                throw new CodexAppServerException("Unknown method", refused: true);
            return Task.FromResult(Json(result ?? new { }));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static object Thread(object[] turns) => new
    {
        id = "t1", name = "Example chat", preview = "", cwd = Folder, model = "gpt-test", turns
    };

    private static object Turn(string status, string user, string? clientId, params string[] replies) => new
    {
        id = clientId ?? user, status,
        completedAt = status == "inProgress" ? null : (long?)1_800_000_000,
        items = new object[] { new { type = "userMessage", id = "u", clientId, content = new[] { new { type = "text", text = user } } } }
            .Concat(replies.Select((text, i) => (object)new { type = "agentMessage", id = $"a{i}", text })).ToArray()
    };

    private static async Task<(CodexAppServerBackend Chat, ChatSession Session)> ConnectAsync(Server server)
    {
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server));
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.Start();
        return (chat, await opened.Task.WaitAsync(Timeout));
    }

    [Fact]
    public void ReadsHistoryTitlesAndProjects()
    {
        var thread = Json(new
        {
            name = "", preview = "Fix the overlay\nand more", cwd = Folder,
            turns = new[] { Turn("completed", "Hello", null, "Looking now.", "**Done**") }
        });
        var history = CodexThreads.History(thread.Items("turns"));
        Assert.Equal(["user", "assistant"], history.Select(m => m.Role));
        Assert.Equal("Looking now.\n\n**Done**", history[1].Text);
        Assert.Equal("Fix the overlay and more", CodexThreads.Title(thread));

        Assert.Equal("example", CodexThreads.Project(thread)?.Name);
    }

    [Fact]
    public async Task CodexDesktopRunsAQueuedMessage()
    {
        string? clientId = null;
        var reads = 0;
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            // While Codex Desktop runs the turn, app-server reports it as interrupted with no completion time.
            "thread/read" => new { thread = Thread(clientId == null ? [] : ++reads < 4
                ? [Running(Turn("interrupted", "Hi", clientId, "Working"))] : [Turn("completed", "Hi", clientId, "Done")]) },
            "thread/queue/add" => Queued(clientId = data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = Array.Empty<object>() },
            _ => null
        });
        var (chat, session) = await ConnectAsync(server);
        Assert.Equal("Example chat", session.Title);
        Assert.Equal("example", session.Project?.Name);

        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.SendFinished += (success, _, _) => sent.TrySetResult(success);
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", [[1, 2, 3]]));

        Assert.True(await sent.Task.WaitAsync(Timeout));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Done", reply);
        Assert.False(server.Called("thread/queue/start"));
        var input = server.Calls.Single(c => c.Method == "thread/queue/add").Params.Prop("input").Items().ToList();
        Assert.Equal(["text", "localImage"], input.Select(i => i.Str("type")));
        await chat.DisposeAsync();
    }

    private static object Running(object turn)
    {
        var json = JsonSerializer.SerializeToNode(turn)!.AsObject();
        json["completedAt"] = null;
        return json;
    }

    private static object Queued(string clientId, JsonElement data) =>
        new { queuedSubmission = new { id = "q1", clientUserMessageId = clientId, input = data.Prop("input") } };

    [Fact]
    public async Task PollsTurnStatusAndStreamsOnlyNewDesktopItems()
    {
        string? clientId = null;
        var itemReads = 0;
        var previous = Turn("completed", "Hi", "old", "Previous answer.");
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/turns/list":
                    if (clientId == null || data.Str("cursor") == "older") return new { data = new[] { previous } };
                    if (data.Str("itemsView") == "summary")
                        return new { data = new[] { Running(Turn("interrupted", "Hi", clientId)) } };
                    return new
                    {
                        data = new[] { new { id = clientId, status = itemReads < 2 ? "inProgress" : "completed" } },
                        nextCursor = "older"
                    };
                case "thread/items/list":
                    itemReads++;
                    return itemReads switch
                    {
                        1 => new { data = new[] { new { item = new { id = "a", type = "agentMessage", text = "Working." } } },
                            nextCursor = "next" },
                        2 => new { data = new[] { new { item = new { id = "tool", type = "commandExecution" } } } },
                        _ => new { data = new[] { new { item = new { id = "b", type = "agentMessage",
                            text = "| Item | Value |\n| --- | --- |\n| Count | 2 |\n\n**Done.**" } } } }
                    };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        await using var cleanup = chat;
        Assert.Equal("Previous answer.", session.History![1].Text);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        var speech = new List<(string Text, bool Final)>();
        chat.LocalVoiceUpdated += (text, final) => speech.Add((text.ReplaceLineEndings("\n"), final));
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) replies.Add(text); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Working.", replies[0]);
        Assert.Contains("Count", replies[1]);
        Assert.EndsWith("Done.", replies[1]);
        Assert.Equal([("Working.", false), ("Working.\nDone.", false), ("Working.\nDone.", true)], speech);
        Assert.DoesNotContain(server.Calls, c => c.Method == "thread/read" && c.Params.Bool("includeTurns"));
        var pages = server.Calls.Where(c => c.Method == "thread/turns/list").Select(c => c.Params).ToList();
        Assert.Equal(10, Assert.Single(pages, p => p.Str("itemsView") == "full").Num("limit"));
        Assert.Equal(1, Assert.Single(pages, p => p.Str("itemsView") == "summary").Num("limit"));
        Assert.Equal("notLoaded", pages[^1].Str("itemsView"));
        var items = server.Calls.Where(c => c.Method == "thread/items/list").Select(c => c.Params).ToList();
        Assert.All(items, p => Assert.Equal(clientId, p.Str("turnId")));
        Assert.Equal("u", items[0].Prop("cursor").Str("itemId"));
        Assert.Equal("next", items[1].Str("cursor"));
        Assert.Equal("tool", items[2].Prop("cursor").Str("itemId"));
    }

    [Fact]
    public void RepeatedTextOnlyMatchesANewTurnWithoutAClientId()
    {
        var old = Json(Turn("completed", "Hi", null));
        var other = Json(Turn("completed", "Hi", "other"));
        Assert.Null(CodexThreads.FindTurn([other, old], "ours", "Hi", old.Str("id")));
        Assert.Equal(old, CodexThreads.FindTurn([old], "ours", "Hi", ""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamsAutoStartedTurnsAndIgnoresOtherTurns(bool startsOnAdd)
    {
        Server? server = null;
        string? clientId = null;
        object? turn = null;
        void AutoStart()
        {
            turn = Turn("inProgress", "Hi", clientId);
            server!.Notify("turn/started", new { threadId = "t1", turn = new { id = "other" } });
            server.Notify("turn/started", new { threadId = "t1", turn });
            server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "other", itemId = "a", delta = "Wrong." });
            server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "other", status = "completed" } });
            server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = "First." });
        }
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = turn == null ? Array.Empty<object>() : new[] { turn } };
                case "thread/queue/add":
                    clientId = data.Str("clientUserMessageId");
                    if (startsOnAdd) AutoStart();
                    return Queued(clientId, data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/resume": AutoStart(); return new { };
                case "thread/queue/start": throw new CodexAppServerException("queued submission not found", refused: true);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        await using var cleanup = chat;
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new List<(string Text, bool Final)>();
        chat.LocalVoiceUpdated += (text, final) => speech.Add((text, final));
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) first.TrySetResult(text); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
        Assert.Equal("First.", await first.Task.WaitAsync(Timeout));
        Assert.False(done.Task.IsCompleted);
        Assert.False(server.Called("thread/items/list"));
        server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = "txt is ready." });
        var completed = new { threadId = "t1", turnId = clientId, item = new { type = "agentMessage", id = "a", text = "First.txt is ready." } };
        server.Notify("item/completed", completed);
        server.Notify("item/completed", completed);
        server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = " Late." });
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = clientId, status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal([("First.txt is ready.", false), ("First.txt is ready.", true)], speech);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunsTheMessageWhenNoAppPicksItUp(bool alreadyLoaded)
    {
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/loaded/list": return new { data = alreadyLoaded ? new[] { "t1" } : Array.Empty<string>() };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    Task.Run(async () =>
                    {
                        await Task.Delay(30);
                        server!.Notify("turn/started", new { threadId = "t1", turn = new { id = "turn1" } });
                        server.Notify("item/agentMessage/delta", new { threadId = "t1", itemId = "a", delta = "Hel" });
                        server.Notify("item/agentMessage/delta", new { threadId = "t1", itemId = "a", delta = "lo" });
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
                    });
                    return new { };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Hello", reply);
        var resume = Assert.Single(server.Calls, c => c.Method == "thread/resume").Params;
        AssertLocalMemory(resume);
        Assert.False(resume.TryGetProperty("developerInstructions", out _));
        var polls = server.Calls.Count(c => c.Method == "thread/turns/list" && c.Params.Str("itemsView") == "notLoaded");
        if (alreadyLoaded) Assert.Equal(2, polls); // Baseline and first queue check, no pickup delay.
        else Assert.True(polls > 2);
        Assert.Equal("q1", server.Calls.Single(c => c.Method == "thread/queue/start").Params.Str("queuedSubmissionId"));
        await chat.DisposeAsync();
    }

    [Fact]
    public async Task KeepsWaitingWhenCodexDesktopOwnsTheChat()
    {
        var started = 0;
        string? clientId = null;
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                // Codex Desktop picks the message up late, after LiveAI's resume was refused.
                case "thread/read":
                    return new { thread = Thread(clientId != null && Volatile.Read(ref started) > 0
                        ? [Turn("completed", "Hi", clientId, "From Desktop")] : []) };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/resume":
                    Interlocked.Increment(ref started);
                    throw new CodexAppServerException("thread t1 already has an active writer", refused: true);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("From Desktop", reply);
        Assert.Equal(1, started);
        Assert.False(server.Called("thread/queue/start"));
        await chat.DisposeAsync();
    }

    [Fact]
    public async Task InterruptsTheOwnedTurnBeforeSendingAFollowUpFromItsCompletionHandler()
    {
        Server? server = null;
        var submissions = 0;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add":
                    submissions++;
                    return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    var id = $"turn{submissions}";
                    if (submissions > 1)
                    {
                        server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "turn1", itemId = "a", delta = "Late." });
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "interrupted" } });
                    }
                    server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = id, itemId = "a",
                        delta = submissions == 1 ? "Partial." : "New answer." });
                    if (submissions > 1)
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id, status = "completed" } });
                    return new { turn = new { id } };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        await using var cleanup = chat;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        var speech = new List<string>();
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetException(new Exception(error)); };
        chat.ResponseChanged += (_, text) =>
        {
            if (text.Length > 0) replies.Add(text);
            if (text == "Partial.") chat.RequestStopReply();
        };
        chat.LocalVoiceUpdated += (text, _) => speech.Add(text);
        chat.ResponseFinished += (ok, message) =>
        {
            if (message == "Stopped" && submissions == 1)
                chat.RequestSend(new ChatRequest(session.Id, "New question", [[1, 2, 3]]));
            else done.TrySetResult(ok);
        };
        chat.RequestSend(new ChatRequest(session.Id, "First question", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Partial.", "New answer."], replies);
        Assert.Equal(["New answer."], speech);
        var calls = server.Calls.Where(c => c.Method is "thread/queue/add" or "turn/interrupt").ToList();
        Assert.Equal(["thread/queue/add", "turn/interrupt", "thread/queue/add"], calls.Select(c => c.Method));
        Assert.Equal("turn1", calls[1].Params.Str("turnId"));
        var input = calls[2].Params.Items("input").ToList();
        Assert.Equal("New question", input[0].Str("text"));
        Assert.Equal("localImage", input[1].Str("type"));
    }

    [Fact]
    public async Task WaitsBehindABusyChatAndWithdrawsOnStop()
    {
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            // Codex Desktop is still answering an earlier message.
            "thread/read" => new { thread = Thread([Turn("inProgress", "Earlier", "other")]) },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            _ => null
        });
        var (chat, session) = await ConnectAsync(server);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ResponseFinished += (_, message) => done.TrySetResult(message);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        await Task.Delay(CodexAppServerBackend.PickupWait * 4);
        Assert.False(server.Called("thread/queue/start"));
        chat.RequestStopReply();
        Assert.Equal("Stopped", await done.Task.WaitAsync(Timeout));
        Assert.Equal("q1", server.Calls.Single(c => c.Method == "thread/queue/delete").Params.Str("queuedSubmissionId"));
        await chat.DisposeAsync();
    }

    private static void AssertLocalMemory(JsonElement parameters)
    {
        var config = parameters.Prop("config");
        Assert.True(config.Prop("features.memories").GetBoolean());
        Assert.True(config.Prop("memories.use_memories").GetBoolean());
        Assert.True(config.Prop("memories.generate_memories").GetBoolean());
    }

    [Fact]
    public async Task NewChatsUseLocalProjectsByPromptNameAndKeepTheLatestInstructions()
    {
        var server = new Server((method, data) => method == "thread/list" && data.Prop("limit").GetInt32() > 1
            ? new { data = new[] { new { cwd = Folder }, new { cwd = Folder.ToUpperInvariant() } } } : null);
        var (chat, initial) = await ConnectAsync(server);
        await using var cleanup = chat;
        chat.OpeningPrompt = new("custom", "Guide", "Give one hint.");
        var projects = new TaskCompletionSource<IReadOnlyList<ChatProject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ProjectsLoaded += (_, items, _) => projects.TrySetResult(items);
        chat.RequestProjects(initial.Id);
        var list = await projects.Task.WaitAsync(Timeout);
        Assert.Equal(["LiveAI - Guide", "example"], list.Select(p => p.Name));
        Assert.Equal(chat.LiveAIProject(), list[0]);
        Assert.All(server.Calls, call => Assert.Equal("thread/list", call.Method));
        Assert.True(server.Calls.Last().Params.Prop("useStateDbOnly").GetBoolean());

        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession>();
        chat.SessionChanged += session => { if (session != null) changes.Writer.TryWrite(session); };
        chat.OpenProjectChat(initial.Id, list[1]);
        var first = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(list[0], first.Project);
        Assert.True(Directory.Exists(first.Project!.Id));
        chat.OpeningPrompt = chat.OpeningPrompt with { Text = "Give two hints." };
        chat.OpenChat(chat.ProviderId);
        var second = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(first.Project, second.Project);
        chat.OpeningPrompt = LiveAI.Core.Configuration.ChatPrompts.Create("en").Selected;
        chat.OpenChat(chat.ProviderId);
        var third = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal("LiveAI - Default", third.Project!.Name);
        Assert.NotEqual(first.Project, third.Project);

        var created = server.Calls.Where(c => c.Method == "project/create").Select(c => c.Params).ToList();
        Assert.Equal(3, created.Count);
        Assert.Equal(created[0].Str("idempotencyKey"), created[1].Str("idempotencyKey"));
        Assert.NotEqual(created[0].Str("idempotencyKey"), created[2].Str("idempotencyKey"));
        Assert.Equal(first.Project.Name, created[0].Str("name"));
        Assert.Equal(first.Project.Id, Assert.Single(created[0].Items("roots")).Str("path"));
        Assert.Equal("source", Assert.Single(created[0].Prop("metadata").EnumerateObject()).Name);
        var starts = server.Calls.Where(c => c.Method == "thread/start").Select(c => c.Params).ToList();
        Assert.Equal(3, starts.Count);
        Assert.All(starts, AssertLocalMemory);
        Assert.Equal("local-id", starts[0].Str("projectId"));
        Assert.Equal(first.Project.Id, starts[0].Str("cwd"));
        Assert.Equal("Give one hint.", starts[0].Str("developerInstructions"));
        Assert.Equal("Give two hints.", starts[1].Str("developerInstructions"));
        Assert.DoesNotContain("Ready", starts[2].Str("developerInstructions"));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task OlderServersCanUseThePromptFolderWithoutNativeProjects()
    {
        var server = new Server((method, _) => method == "project/create"
            ? throw new CodexAppServerException("Missing", refused: true, code: -32601) : null);
        var (chat, initial) = await ConnectAsync(server);
        await using var cleanup = chat;
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.OpenProjectChat(initial.Id, chat.LiveAIProject(), new("custom", "../unsafe", "Custom"));
        var project = (await opened.Task.WaitAsync(Timeout)).Project!;
        Assert.True(LocalProjects.IsManaged(project));
        Assert.Equal(Path.GetDirectoryName(chat.LiveAIProject().Id), Path.GetDirectoryName(project.Id));
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal(project.Id, start.Str("cwd"));
        Assert.False(start.TryGetProperty("projectId", out _));
        AssertLocalMemory(start);
    }

    [Theory]
    [InlineData("project/create")]
    [InlineData("thread/start")]
    public async Task DraftQuestionIsNotSentToAnUnexpectedLocalProject(string missingLink)
    {
        var server = new Server((method, _) => method switch
        {
            "project/create" when missingLink == method => new { project = new { id = "local-only" } },
            "thread/start" => new { thread = new { id = "unassigned" } },
            _ => null
        });
        var (chat, draft) = await ConnectAsync(server);
        await using var cleanup = chat;
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (_, _, error) => result.TrySetResult(error);
        chat.RequestSend(new(draft.Id, "Question?", []));
        Assert.Equal(CodexProjects.OpenFailed, await result.Task.WaitAsync(Timeout));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Theory]
    [InlineData("en", "Ready")]
    [InlineData("zh", "准备好了")]
    public void ProjectInstructionsOmitTheBuiltInSetupAcknowledgment(string language, string ready)
    {
        var prompt = LiveAI.Core.Configuration.ChatPrompts.Create(language).Selected;
        var instructions = CodexProjects.Instructions(prompt);
        Assert.NotEmpty(instructions);
        Assert.StartsWith(instructions, prompt.Text);
        Assert.DoesNotContain(ready, instructions);
    }

    [Fact]
    public async Task FirstCodexQuestionUsesThePromptProjectWithoutSendingSetup()
    {
        var turns = new List<object>();
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = Array.Empty<object>() };
                case "thread/start": return new { thread = new { id = "t", projectId = "local-id" } };
                case "thread/read": return new { thread = new { id = "t", turns } };
                case "thread/queue/add":
                    var id = data.Str("clientUserMessageId");
                    turns.Add(Turn("completed", data.Items("input").First().Str("text"), id, "Answer"));
                    return Queued(id, data);
                default: return null;
            }
        });
        var (chat, draft) = await ConnectAsync(server);
        await using var cleanup = chat;
        chat.OpeningPrompt = new("a", "Coach", "Give hints.");
        ChatSession? started = null;
        chat.SessionChanged += s => started = s;
        var done = System.Threading.Channels.Channel.CreateUnbounded<string>();
        chat.SendFinished += (ok, _, error) => { if (!ok) done.Writer.TryWrite(error); };
        chat.ResponseFinished += (_, error) => done.Writer.TryWrite(error);
        var replies = new List<string>();
        chat.ResponseChanged += (_, reply) => replies.Add(reply);
        foreach (var question in new[] { "Question?", "Another?" })
        {
            chat.RequestSend(new(draft.Id, question, []));
            Assert.Equal("", await done.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        }
        Assert.Equal(draft.Id, started!.Id);
        Assert.Equal("LiveAI - Coach", started.Project!.Name);
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal("local-id", start.Str("projectId"));
        Assert.Equal("Give hints.", start.Str("developerInstructions"));
        Assert.Equal(["Question?", "Another?"], server.Calls.Where(c => c.Method == "thread/queue/add")
            .Select(c => c.Params.Items("input").First().Str("text")));
        Assert.DoesNotContain("Ready", replies);
        Assert.Contains("Answer", replies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchingToLiveAIDefaultClearsThePreviousViewBeforeLoadingHistory(bool hasHistory)
    {
        string? target = null;
        var server = new Server((method, data) => method switch
        {
            "thread/list" when data.Str("cwd") == "" => new { data = new[] { Thread([]) } },
            "thread/list" => new { data = hasHistory ? new[] { new { id = "default" } } : [] },
            "thread/read" when data.Str("threadId") == "default" => new { thread = new
            {
                id = "default", cwd = target, turns = new[] { Turn("completed", "New question", null, "New answer") }
            } },
            "thread/read" => new { thread = Thread([Turn("completed", "Old question", null, "Old answer")]) },
            _ => null
        });
        var (chat, first) = await ConnectAsync(server);
        await using var cleanup = chat;
        Assert.Equal("Old answer", first.History!.Last().Text);
        chat.OpeningPrompt = new("default", "Default", "Reply Ready.");
        var project = chat.LiveAIProject();
        target = project.Id;
        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession?>();
        chat.SessionChanged += session => changes.Writer.TryWrite(session);
        chat.SwitchProject(first.Id, project);
        Assert.Null(await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        var next = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(project, next!.Project);
        Assert.Equal(hasHistory ? new[] { "New question", "New answer" } : [], next.History!.Select(m => m.Text));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task SelectingNoneClearsTheConversationWithoutOpeningOrSendingAndSurvivesReconnect()
    {
        var server = new Server((method, _) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" => new { thread = Thread([Turn("completed", "Old question", null, "Old answer")]) },
            _ => null
        });
        var (chat, first) = await ConnectAsync(server);
        await using var cleanup = chat;
        Assert.NotNull(first.Project);
        Assert.Equal("Old answer", first.History!.Last().Text);
        chat.RestoreChat = "t1";
        chat.OpeningPrompt = new("coach", "Coach", "Give hints.");
        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession?>();
        chat.SessionChanged += session => changes.Writer.TryWrite(session);
        var calls = server.Calls.Count;
        chat.SwitchProject(first.Id, null);
        Assert.Null(await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        var draft = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.NotEqual(first.Id, draft!.Id);
        Assert.Null(draft.Project);
        Assert.Empty(draft.History!);
        Assert.Empty(draft.Title!);
        var rejected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (_, _, message) => rejected.TrySetResult(message);
        chat.RequestSend(new(first.Id, "Stale question", []));
        Assert.Contains("changed", await rejected.Task.WaitAsync(Timeout));

        chat.RequestReconnect();
        Assert.Null(await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        var reopened = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Null(reopened!.Project);
        Assert.Empty(reopened.History!);
        Assert.Equal(calls, server.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendsTheFirstMessageOfANewChat(bool clearProject)
    {
        string? clientId = null;
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = data.Str("cwd").Length > 0 ? Array.Empty<object>() : new[] { Thread([]) } };
                case "thread/start": return new { thread = new { id = "t2", projectId = "local-id" } };
                // A chat without a sent message has no saved turns, and the app server refuses to list them.
                case "thread/read" when data.Prop("includeTurns").ValueKind == JsonValueKind.True && clientId == null:
                    throw new CodexAppServerException("list_turns is not supported yet", refused: true);
                case "thread/read":
                    return new { thread = new { id = "t2", name = "New chat", cwd = Folder,
                        turns = clientId == null ? [] : new[] { Turn("completed", "Hi", clientId, "Welcome") } } };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = Array.Empty<object>() };
                default: return null;
            }
        });
        var (chat, first) = await ConnectAsync(server);
        var draft = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null && session.Id != first.Id) draft.TrySetResult(session); };
        chat.SwitchProject(first.Id, clearProject ? null : first.Project!);
        var session = await draft.Task.WaitAsync(Timeout);
        Assert.Equal(clearProject ? null : first.Project, session.Project);

        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        var title = "";
        chat.SendFinished += (success, _, message) => sent.TrySetResult(success ? "" : message);
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ConversationTitleChanged += (_, text) => title = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.Equal("", await sent.Task.WaitAsync(Timeout));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Welcome", reply);
        Assert.Equal("New chat", title);
        Assert.Equal("t2", server.Calls.Single(c => c.Method == "thread/queue/add").Params.Str("threadId"));
        Assert.Equal("LiveAI - None", Assert.Single(server.Calls, c => c.Method == "project/create").Params.Str("name"));
        Assert.False(Assert.Single(server.Calls, c => c.Method == "thread/start").Params.TryGetProperty("developerInstructions", out _));
        Assert.NotEqual(Folder, Assert.Single(server.Calls, c => c.Method == "thread/start").Params.Str("cwd"));
        await chat.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopensTheLastChatAtStart(bool exists)
    {
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" when data.Str("threadId") == "saved" => exists
                ? new { thread = new { id = "saved", name = "Saved chat", cwd = Folder, turns = new[] { Turn("completed", "Hi", null, "Hello") } } }
                : throw new CodexAppServerException("thread not found: saved", refused: true),
            "thread/read" => new { thread = Thread([]) },
            _ => null
        });
        var opened = new List<string>();
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { RestoreChat = "saved" };
        chat.ChatOpened += opened.Add;
        var session = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) session.TrySetResult(s); };
        chat.Start();
        var first = await session.Task.WaitAsync(Timeout);

        Assert.Equal(exists ? "Saved chat" : "Example chat", first.Title);
        Assert.Equal(exists ? 2 : 0, first.History?.Count);
        Assert.Equal([exists ? "saved" : "t1"], opened);
        await chat.DisposeAsync();
    }
}
