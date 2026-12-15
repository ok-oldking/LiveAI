using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public class DesktopChatTests
{
    private const string Question = "测试 LiveAI";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    private sealed class Window : IDesktopChatWindow
    {
        public string Editor = "edit";
        public string Text = "";
        public bool Busy;
        public bool NeedsInput;
        public bool Attachment;
        public bool SwitchWhileTyping;
        public int Clicks;
        public int Writes;
        public int Stops;
        public int Polls;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<DesktopControl> Read()
        {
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
            if (Attachment) nodes.Add(new("remove", "button", "Remove attachment"));
            nodes.Add(new(Editor, "composer", "Ask ChatGPT"));
            if (Text.Length > 0) nodes.Add(project);
            if (Busy || Polls == 1) nodes.Add(new("stop", "button", "Stop"));
            else nodes.Add(new("send", "button", "Send", Text.Length > 0));
            return nodes;
        }

        public string Draft(string editorId) => Text;
        public void SetDraft(string editorId, string text)
        {
            Writes++;
            Text = text;
            if (SwitchWhileTyping) Editor = "another-editor";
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
}
