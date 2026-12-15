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

        public Task AttachAsync(string editorId, IReadOnlyList<string> files, CancellationToken token)
        {
            Files = files.ToArray();
            Contents = Files.Select(File.ReadAllBytes).ToArray();
            return Task.CompletedTask;
        }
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
                    result = new { projects = new[] { new { projectId = "p", projectKind = "chatgpt", label = "Games" } } };
                    break;
                case "list_threads":
                    var kind = args.Str("source");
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
                                new { type = "agentMessage", text = fresh ? "New reply" : "Old reply" }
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
