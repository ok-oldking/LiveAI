using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public class DesktopProjectTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    private sealed class Window : IDesktopChatWindow
    {
        public string Screen = "First";
        public bool Empty;
        public bool MixedMode;
        public bool FailNavigation;
        public int Reads;
        public List<string> Actions = [];
        private string _text = "";
        public IReadOnlyList<DesktopControl> Read()
        {
            Reads++;
            if (FailNavigation && Screen == "Existing") throw new InvalidOperationException();
            var nodes = new List<DesktopControl>
            {
                new("doc", "document", Screen), new("new", "button", "New chat"),
                new("games", "button", "New chat in Games"), new("section", "list", "Chats in Games"),
                new("open", "button", "Existing", Current: Screen == "Existing"), new("pin", "button", "Pin chat"),
                new("code", "button", "Start new chat in Games"),
                new("other", "button", "Start new chat in Other"),
                new("header", "banner", ""), new("main", "main", "")
            };
            if (Empty) nodes.RemoveAll(n => n.Id is "open" or "pin");
            if (MixedMode) nodes.RemoveAll(n => n.Id == "code");
            if (Screen == "Draft") nodes.Add(new("draft", "button", "Change project: Games"));
            if (Screen is "Existing" or "Generated title")
            {
                nodes.AddRange([
                    new("user", "heading", "You said:"), new("message", "description", "Opening instructions"),
                    new("copy-message", "button", "Copy message"), new("assistant", "heading", "ChatGPT said:"),
                    new("reply", "description", "Ready"), new("copy", "button", "Copy")
                ]);
            }
            nodes.Add(new(Screen, "composer", "Ask ChatGPT"));
            if (MixedMode && Screen != "First") nodes.Add(new("permissions", "button", "Change permissions"));
            nodes.Add(new("send", "button", "Send", _text.Length > 0));
            return nodes;
        }
        public string Draft(string editorId) => _text;
        public Task SetDraftAsync(string editorId, string text, CancellationToken token)
        {
            Assert.Equal("Opening instructions", text);
            _text = text;
            return Task.CompletedTask;
        }
        public void Invoke(string id)
        {
            Actions.Add(id);
            Screen = id switch
            {
                "open" => "Existing", "games" => "Draft", "new" => "ChatGPT", "send" => "Generated title",
                _ => throw new InvalidOperationException()
            };
            _text = "";
        }
        public void Show() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SwitchingProjectOpensTheLatestChatOrAnEmptyDraftWithoutSending(bool empty, bool mixedMode = false)
    {
        var window = new Window { Empty = empty, MixedMode = mixedMode };
        await using var backend = new DesktopChatBackend(window)
        {
            OpeningPrompt = new ChatPrompt("default", "Default", "Unsent instructions")
        };
        var project = new ChatProject("games", "Games", "ChatGPT");
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<bool>();
        backend.ConnectionChanged += connections.Add;
        backend.SessionChanged += session =>
        {
            if (session?.Title == "First")
            {
                connections.Clear();
                backend.SwitchProject(session.Id, project);
            }
            else if (session != null) opened.TrySetResult(session);
        };
        backend.OpeningFailed += error => opened.TrySetException(new Exception(error));
        backend.Start();
        var result = await opened.Task.WaitAsync(Timeout);
        Assert.Equal(project, result.Project);
        Assert.Equal(empty ? "" : "Existing", result.Title);
        Assert.Equal(empty ? 0 : 2, result.History!.Count);
        Assert.Equal([empty ? "games" : "open"], window.Actions);
        Assert.DoesNotContain(false, connections);
        Assert.Equal(3, window.Reads); // initial session, sidebar, destination
    }

    [Fact]
    public async Task FailedProjectSwitchKeepsConnectionAndAllowsRetryFromTheSameSession()
    {
        var window = new Window { FailNavigation = true };
        await using var backend = new DesktopChatBackend(window);
        var ready = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SessionChanged += session => { if (session != null) ready.TrySetResult(session); };
        backend.OpeningFailed += _ => failure.TrySetResult();
        backend.Start();
        var initial = await ready.Task.WaitAsync(Timeout);
        var project = Assert.Single(backend.CachedProjects, p => p.Source == "ChatGPT");
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SwitchProject(initial.Id, project);
        await failure.Task.WaitAsync(Timeout);
        Assert.Equal(initial.Id, backend.CurrentSessionId);
        Assert.True(backend.Connection.Connected);
        Assert.False(backend.Connection.Connecting);
        window.FailNavigation = false;
        window.Screen = "First";
        backend.SwitchProject(initial.Id, project);
        Assert.Equal(project, (await ready.Task.WaitAsync(Timeout)).Project);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("default")]
    [InlineData("existing")]
    [InlineData("unscoped")]
    public async Task SearchScopesNewChatsAndAppliesOnlyMissingPrompts(string scenario)
    {
        var window = new Window();
        await using var backend = new DesktopChatBackend(window)
        {
            OpeningPrompt = scenario is "none" or "unscoped" ? new ChatPrompt("none", "None", "") :
                new ChatPrompt("default", "Default", "Opening instructions")
        };
        var ready = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var projects = new TaskCompletionSource<IReadOnlyList<ChatProject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chats = new TaskCompletionSource<IReadOnlyList<RecentChat>>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ProjectsLoaded += (_, entries, _) => projects.TrySetResult(entries);
        backend.RecentChatsLoaded += (_, entries, _) => chats.TrySetResult(entries);
        backend.SessionChanged += session => { if (session != null) ready.TrySetResult(session); };
        backend.OpeningFailed += error => ready.TrySetException(new Exception(error));
        var replies = 0;
        backend.ResponseChanged += (_, _) => replies++;
        backend.Start();
        var initial = await ready.Task.WaitAsync(Timeout);
        Assert.Equal("First", initial.Title);
        backend.RequestProjects(initial.Id);
        var matches = (await projects.Task.WaitAsync(Timeout)).Where(p => p.Matches(" gAmE ")).ToList();
        Assert.Equal(1, window.Reads);
        Assert.Equal(2, matches.Count);
        var games = matches.Single(p => p.Source == "ChatGPT");
        backend.RequestRecentChats(initial.Id, games);
        var entries = await chats.Task.WaitAsync(Timeout);
        Assert.All(entries, chat => Assert.Equal(games, chat.Scope));
        var conversation = Assert.Single(entries, c => !c.StartsChat);
        Assert.Empty(window.Actions);
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scenario == "existing") backend.OpenRecentChat(initial.Id, conversation);
        else if (scenario == "unscoped") backend.OpenChat(DesktopChatBackend.Id);
        else backend.OpenProjectChat(initial.Id, games);
        var opened = await ready.Task.WaitAsync(Timeout);
        Assert.Equal(scenario == "unscoped" ? null : games, opened.Project);
        Assert.Equal(0, replies);
        Assert.Empty(opened.History!);
        if (scenario == "existing") Assert.Equal(["open"], window.Actions);
        if (scenario == "none") Assert.Equal(["games"], window.Actions);
        if (scenario == "unscoped") Assert.Equal(["new"], window.Actions);
        if (scenario == "default")
        {
            Assert.Equal(["games", "send"], window.Actions);
            Assert.Equal("Generated title", opened.Title);
        }
    }
}
