using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public class DesktopChatTests
{
    private const string Question = "测试 LiveAI";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    private class Window : IDesktopChatWindow
    {
        public string Editor = "edit";
        public string Text = "";
        public bool Busy;
        public bool NeedsInput;
        public bool Attachment;
        public string[] Files = [];
        public bool LoseUpload;
        public bool HideWindow;
        public bool SwitchWhileTyping;
        public int Clicks;
        public int Writes;
        public int Stops;
        public int Polls;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<DesktopControl> Read()
        {
            if (HideWindow) return [];
            var nodes = new List<DesktopControl>
            {
                new("doc", "document", "ChatGPT"),
                new("new", "button", "New chat"),
                new("project", "button", "New chat in Example"),
                new("list", "list", "Chats in Example"),
                new("chat", "button", "游戏聊天"),
                new("status", "description", "Needs input"),
                new("pin", "button", "Pin chat"),
                new("archive", "button", "Archive chat"),
                new("header", "banner", ""),
                new("main", "main", "")
            };
            var project = new DesktopControl("projectButton", "button", "Change project: Example");
            if (Text.Length == 0) nodes.Add(project);
            if (Clicks > 0)
            {
                if (++Polls == 2) return []; // the app replaces the provisional response
                nodes.AddRange([
                    new(Polls == 1 ? "temporary" : "persisted", "heading", "You said:"),
                    new("q", "description", Question),
                    new("copy-user", "button", "Copy message"),
                    new("a", "heading", "ChatGPT said:"),
                    new("answer", "description", Polls == 1 ? "Part" : "Complete")
                ]);
                if (Polls > 2) nodes.Add(new("copy", "button", "Copy"));
            }
            if (NeedsInput)
            {
                nodes.Add(new("clarification", "composer", "Or write your own response"));
                nodes.Add(new("answer", "button", "Send"));
            }
            if (Clicks == 0 && (!LoseUpload || Writes == 0))
                foreach (var file in Files) nodes.Add(new(file, "button", $"Remove {Path.GetFileName(file)}"));
            if (Attachment) nodes.Add(new("remove", "button", "Remove attachment"));
            nodes.Add(new(Editor, "composer", "Ask ChatGPT"));
            if (Text.Length > 0) nodes.Add(project);
            if (Busy || Polls == 1) nodes.Add(new("stop", "button", "Stop"));
            else nodes.Add(new("send", "button", "Send", Text.Length > 0));
            return nodes;
        }

        public string Draft(string editorId) => Text;
        public Task SetDraftAsync(string editorId, string text, CancellationToken token)
        {
            Writes++;
            Text = text;
            if (SwitchWhileTyping) Editor = "another-editor";
            return Task.CompletedTask;
        }
        public void Invoke(string buttonId)
        {
            if (buttonId == "stop") { Stops++; return; }
            Assert.Equal("send", buttonId);
            Clicks++;
            Started.TrySetResult();
        }
        public void Show() { }
    }

    private static async Task<ChatSession> Connect(DesktopChatBackend backend)
    {
        var ready = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += s => { if (s != null) ready.TrySetResult(s); };
        backend.Start();
        return await ready.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task FollowsVisibleConversationWithoutSendingAnOpeningPromptOrReplayingStaleInput()
    {
        var window = new Window();
        await using var backend = new DesktopChatBackend(window)
        {
            OpeningPrompt = new ChatPrompt("default", "Default", "Unsent instructions")
        };
        var previous = await Connect(backend);
        var switched = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += session => { if (session != null) switched.TrySetResult(session); };
        window.Editor = "new chat editor";
        window.Text = "desktop draft";
        backend.CheckActiveChat(previous.Id);
        var current = await switched.Task.WaitAsync(Timeout);
        Assert.NotEqual(previous.Id, current.Id);
        var send = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SendFinished += (ok, _, _) => send.TrySetResult(ok);
        backend.RequestSend(new(previous.Id, Question, []));
        Assert.False(await send.Task.WaitAsync(Timeout));
        Assert.Equal("desktop draft", window.Text);
        Assert.Equal(0, window.Writes);
        Assert.Equal(0, window.Clicks);
    }

    [Fact]
    public async Task AttachesWithoutTypingAndExposesProjectChatsButNotArchiveActions()
    {
        var settings = new AppSettings { DefaultProvider = DesktopChatBackend.Id };
        settings.Normalize();
        Assert.Equal(DesktopChatBackend.Id, settings.DefaultProvider);
        var window = new Window();
        await using var backend = new DesktopChatBackend(window);
        var session = await Connect(backend);
        Assert.Equal("ChatGPT · Example", session.Label);
        var result = new TaskCompletionSource<IReadOnlyList<RecentChat>>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.RecentChatsLoaded += (_, items, _) => result.TrySetResult(items);
        backend.RequestRecentChats(session.Id);
        var chats = await result.Task.WaitAsync(Timeout);
        Assert.Equal(["New chat in Example", "游戏聊天"], chats.Select(c => c.Title));
        Assert.Equal("Example", chats[1].Project);
        Assert.Equal(0, window.Writes);
        Assert.Equal(0, window.Clicks);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("changed")]
    [InlineData("stale")]
    [InlineData("busy")]
    [InlineData("clarification")]
    [InlineData("attachment")]
    [InlineData("screenshot")]
    [InlineData("race")]
    public async Task RejectsUnsafeOrUnsupportedSends(string scenario)
    {
        var window = new Window();
        await using var backend = new DesktopChatBackend(window);
        var session = await Connect(backend);
        window.NeedsInput = scenario == "clarification";
        window.Busy = scenario == "busy";
        window.Attachment = scenario == "attachment";
        window.SwitchWhileTyping = scenario == "race";
        if (scenario == "draft") window.Text = "user draft";
        if (scenario == "changed") window.Editor = "other";
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SendFinished += (ok, _, _) => result.TrySetResult(ok);
        backend.RequestSend(new(scenario == "stale" ? "old" : session.Id, Question, scenario == "screenshot" ? [[1]] : []));
        Assert.False(await result.Task.WaitAsync(Timeout));
        Assert.Equal(0, window.Clicks);
        Assert.Equal(scenario == "race" ? 1 : 0, window.Writes);
        if (scenario == "draft") Assert.Equal("user draft", window.Text);
    }

    [Fact]
    public async Task StopCanCancelTheSubmittedTurnBeforeTheFirstPoll()
    {
        var window = new Window();
        await using var backend = new DesktopChatBackend(window);
        var session = await Connect(backend);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ResponseFinished += (_, status) => done.TrySetResult(status);
        backend.RequestSend(new(session.Id, Question, []));
        await window.Started.Task.WaitAsync(Timeout);
        backend.RequestStopReply();
        Assert.Equal("Stopped", await done.Task.WaitAsync(Timeout));
        Assert.Equal(1, window.Stops);
        Assert.Equal(1, window.Clicks);
    }

    [Fact]
    public async Task StreamsTheNewAnswerAcrossRefreshWithoutResending()
    {
        var window = new Window();
        await using var backend = new DesktopChatBackend(window);
        var session = await Connect(backend);
        var replies = new List<string>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ResponseChanged += (_, text) => replies.Add(text);
        backend.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        backend.RequestSend(new(session.Id, Question, []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Part", "Complete"], replies);
        Assert.Equal(1, window.Clicks);
    }

    private sealed class UploadWindow : Window, IDesktopImageUpload
    {
        public byte[][] Contents = [];
        public bool MenuUnavailable;
        public int AttachAttempts;

        public Task AttachAsync(string editorId, IReadOnlyList<string> files, CancellationToken token)
        {
            AttachAttempts++;
            Files = files.ToArray();
            Contents = Files.Select(File.ReadAllBytes).ToArray();
            if (MenuUnavailable) throw new InvalidOperationException();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task UnavailablePasteMenuDoesNotReplayUploadOrSendTextAlone()
    {
        var window = new UploadWindow { MenuUnavailable = true };
        await using (var backend = new DesktopChatBackend(window))
        {
            var session = await Connect(backend);
            var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.SendFinished += (ok, _, _) => sent.TrySetResult(ok);
            backend.RequestSend(new(session.Id, Question, [[1, 2, 3]]));
            Assert.False(await sent.Task.WaitAsync(Timeout));
        }
        Assert.Equal(1, window.AttachAttempts);
        Assert.Equal(0, window.Writes);
        Assert.Equal(0, window.Clicks);
        Assert.False(File.Exists(Assert.Single(window.Files)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagesAreVerifiedBeforeSendAndRemovedAfterUse(bool loseUpload)
    {
        var window = new UploadWindow { LoseUpload = loseUpload };
        var backend = new DesktopChatBackend(window);
        await using (backend)
        {
            var session = await Connect(backend);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.SendFinished += (ok, _, _) => { if (!ok) done.TrySetResult(false); };
            backend.ResponseFinished += (ok, _) => done.TrySetResult(ok);
            backend.RequestSend(new(session.Id, Question, [[1, 2], [3]]));
            Assert.Equal(!loseUpload, await done.Task.WaitAsync(Timeout));
            Assert.Equal(loseUpload ? 0 : 1, window.Clicks);
            Assert.Equal(new byte[] { 1, 2 }, window.Contents[0]);
            Assert.Equal(new byte[] { 3 }, window.Contents[1]);
        }
        Assert.All(window.Files, path => Assert.False(File.Exists(path)));
    }

    private sealed class Tools : ICodexAppTools
    {
        public int Sends;
        public int Polls;
        public bool LostReceipt;
        public bool PagedWorkspace;
        public string OldReply = "Old reply";
        public string NewReply = "New reply";
        public JsonElement Sent;
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(["gpt-one", "gpt-two"]);

        public Task<JsonElement> CallAsync(string name, object arguments, CancellationToken token)
        {
            var args = JsonSerializer.SerializeToElement(arguments);
            object result;
            switch (name)
            {
                case "list_projects":
                    if (PagedWorkspace)
                    {
                        result = new { projects = new[] {
                            new { projectId = "p", projectKind = "local", label = "Games" },
                            new { projectId = "other", projectKind = "local", label = "Games" }
                        } };
                        break;
                    }
                    result = new { projects = new[] { new { projectId = "p", projectKind = "chatgpt", label = "Games" } } };
                    break;
                case "list_threads":
                    var kind = args.Str("source");
                    if (PagedWorkspace && kind == "codex")
                    {
                        result = args.Str("cursor") == "next"
                            ? new { threads = new[] {
                                new { id = "older", kind, hostId = "local", projectId = "p", title = "Old", updatedAt = 1 },
                                new { id = "codex", kind, hostId = "local", projectId = "p", title = "Latest", updatedAt = 2 }
                            } }
                            : new { nextCursor = "next", threads = new[] {
                                new { id = "other", kind, hostId = "local", projectId = "other", title = "Wrong", updatedAt = 3 }
                            } };
                        break;
                    }
                    result = new { threads = new[] { new { id = kind, kind, hostId = "local", projectId = "p", title = "Shared name" } } };
                    break;
                case "read_thread":
                    var fresh = Sends > 0 && ++Polls > 1;
                    result = new
                    {
                        thread = new { id = args.Str("threadId"), kind = args.Str("threadId"), status = new { type = "idle" } },
                        turns = new[]
                        {
                            new { id = fresh ? "new" : "old", status = "completed", items = new object[]
                            {
                                new { type = "userMessage", content = new[] { new { type = "text", text = Question } } },
                                new { type = "commandExecution", text = "hidden" },
                                new { type = "agentMessage", text = fresh ? NewReply : OldReply }
                            } }
                        }
                    };
                    break;
                case "send_message_to_thread":
                    Sends++;
                    Sent = args;
                    if (LostReceipt) throw new IOException();
                    result = new { threadId = args.Str("threadId") };
                    break;
                default: throw new InvalidOperationException(name);
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FormatsCodexHistoryAndLiveRepliesWhileKeepingSpeechPlain()
    {
        var tools = new Tools { OldReply = "## Heading\n\n**Old** reply", NewReply = "New *reply* with `code`" };
        await using var backend = new DesktopChatBackend(new Window { HideWindow = true }, tools);
        var initial = await Connect(backend);
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        backend.OpenRecentChat(initial.Id, new RecentChat("Shared name", "mcp:codex:codex", [], false));
        var session = await opened.Task.WaitAsync(Timeout);
        var history = session.History!;
        Assert.Equal(Question, history[0].Text);
        Assert.Empty(history[0].Html);
        Assert.Equal("Heading\nOld reply", history[1].Text);
        Assert.Contains("<h2>Heading</h2>", history[1].Html);
        Assert.Contains("<strong>Old</strong>", history[1].Html);

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string text = "", html = "";
        backend.ResponseChanged += (_, value) => text = value;
        backend.ResponseHtmlChanged += (value, _) => html = value;
        backend.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        backend.RequestSend(new(session.Id, Question, []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("New reply with code", text);
        Assert.Contains("<em>reply</em> with <code>code</code>", html);
    }

    private sealed class VisibleChat(Tools tools) : IDesktopChatWindow
    {
        public IReadOnlyList<DesktopControl> Read() =>
        [
            new("doc", "document", "Shared name"),
            new("main", "main", ""),
            new(tools.Sends == 0 ? "previous" : "latest", "heading", "You said:"),
            new("question", "description", Question),
            new("time", "description", "10:50 AM"),
            new("a", "heading", "ChatGPT said:"),
            new("answer", "description", tools.Sends == 0 ? "Old reply" : "New reply"),
            new("copy", "button", "Copy"),
            new("editor", "composer", "Ask ChatGPT")
        ];

        public string Draft(string editorId) => "";
        public Task SetDraftAsync(string editorId, string text, CancellationToken token) => throw new InvalidOperationException();
        public void Invoke(string buttonId) => throw new InvalidOperationException();
        public void Show() => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedVisibleChatUsesMarkdownWhenSyncedAndWindowWhenHistoryLags(bool synced)
    {
        var tools = new Tools { OldReply = "**Old** reply", NewReply = "**New** reply", Polls = synced ? 1 : 0 };
        await using var backend = new DesktopChatBackend(new VisibleChat(tools), tools);
        var session = await Connect(backend);
        Assert.Contains("<strong>Old</strong>", session.History!.Last().Html);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string text = "", html = "";
        backend.ResponseChanged += (_, value) => text = value;
        backend.ResponseHtmlChanged += (value, _) => html = value;
        backend.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        backend.RequestSend(new(session.Id, Question, []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("New reply", text);
        Assert.Equal(synced, html.Contains("<strong>New</strong>"));
        Assert.Equal(1, tools.Sends);
    }

    [Fact]
    public async Task SwitchUsesLatestActivityInTheExactWorkspaceAcrossHistoryPages()
    {
        var tools = new Tools { PagedWorkspace = true };
        await using var backend = new DesktopChatBackend(new UploadWindow { HideWindow = true }, tools);
        var initial = await Connect(backend);
        var project = new ChatProject("p", "Games", "Codex");
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        backend.OpeningFailed += error => opened.TrySetException(new Exception(error));
        backend.SwitchProject(initial.Id, project);
        var latest = await opened.Task.WaitAsync(Timeout);
        Assert.Equal(project, latest.Project);
        Assert.Equal("Latest", latest.Title);
        Assert.Equal([Question, "Old reply"], latest.History!.Select(m => m.Text));
        Assert.Equal(0, tools.Sends);
    }

    [Fact]
    public void LocalModelCacheListsOnlyVisibleChoicesInPriorityOrder()
    {
        var cache = JsonSerializer.SerializeToElement(new { models = new object[] {
            new { slug = "hidden", visibility = "hide" },
            new { slug = "second", visibility = "list", priority = 2 },
            new { slug = "first", visibility = "list", priority = 1 },
            new { slug = "second", visibility = "list" },
            new { visibility = "list" }
        } });
        Assert.Equal(["first", "second"], CodexAppTools.CachedModelIds(cache));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("lost receipt")]
    [InlineData("wrong image target")]
    [InlineData("codex model")]
    public async Task UsesThreadIdAndNeverReplaysAnAmbiguousSend(string scenario)
    {
        var tools = new Tools { LostReceipt = scenario == "lost receipt" };
        var window = new UploadWindow { HideWindow = true };
        await using var backend = new DesktopChatBackend(window, tools);
        var session = await Connect(backend);
        var list = new TaskCompletionSource<IReadOnlyList<RecentChat>>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.RecentChatsLoaded += (_, items, _) => list.TrySetResult(items);
        backend.RequestRecentChats(session.Id);
        var chats = await list.Task.WaitAsync(Timeout);
        Assert.Equal(2, chats.Count);
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        var codex = scenario == "codex model";
        backend.OpenRecentChat(session.Id, chats.Single(c => c.Project == (codex ? "Codex" : "ChatGPT · Games")));
        var selected = await opened.Task.WaitAsync(Timeout);
        Assert.Equal([Question, "Old reply"], selected.History!.Select(m => m.Text));
        if (codex)
        {
            var options = new TaskCompletionSource<ModelPickerState>(TaskCreationOptions.RunContinuationsAsynchronously);
            var chosen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.ModelStateChanged += (_, state) => { if (state.Models.Count > 0) options.TrySetResult(state); };
            backend.ModelSelected += (ok, _) => chosen.TrySetResult(ok);
            backend.RequestModelOptions(selected.Id);
            Assert.Equal(["gpt-one", "gpt-two"], (await options.Task.WaitAsync(Timeout)).Models.Select(m => m.Id));
            backend.RequestSelectModel(selected.Id, "gpt-two", "");
            Assert.True(await chosen.Task.WaitAsync(Timeout));
        }
        window.HideWindow = false;
        // Explicitly selected MCP threads stay pinned to their background target.
        backend.CheckActiveChat(selected.Id);
        var replies = new List<string>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SendFinished += (ok, _, _) => { if (!ok) done.TrySetResult(false); };
        backend.ResponseChanged += (_, text) => replies.Add(text);
        backend.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        bool image = scenario == "wrong image target";
        backend.RequestSend(new(selected.Id, Question, image ? [[1]] : []));
        Assert.Equal(scenario == "text" || codex, await done.Task.WaitAsync(Timeout));
        Assert.Equal(image ? 0 : 1, tools.Sends);
        Assert.Empty(window.Files);
        Assert.Equal(0, window.Writes);
        Assert.Equal(0, window.Clicks);
        if (codex)
        {
            Assert.Equal("gpt-two", tools.Sent.Str("model"));
            Assert.Equal("local", tools.Sent.Str("hostId"));
        }
        if (scenario == "text")
        {
            Assert.Equal(["New reply"], replies);
            Assert.Equal("chatgpt", tools.Sent.Str("threadId"));
            Assert.Equal(Question, tools.Sent.Str("prompt"));
            Assert.False(tools.Sent.TryGetProperty("hostId", out _));
        }
    }
}
