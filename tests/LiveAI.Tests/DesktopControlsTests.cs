using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public sealed class DesktopControlsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(6);

    private sealed class Desktop : IDesktopChatWindow, IDesktopDictationWindow
    {
        public string Title = "Test";
        public string DraftText = "";
        private bool _clearPending;
        public string Model = "GPT-A";
        public string Menu = "";
        public bool ChatGpt;
        public bool FailDismiss;
        public bool Recording;
        public bool Disconnected;
        public List<string> Actions = [];

        public IReadOnlyList<DesktopControl> Read()
        {
            if (Disconnected) throw new InvalidOperationException();
            List<DesktopControl> controls = [new("doc", "document", Title), new("main", "main", "")];
            if (Recording)
            {
                controls.Add(new("cancel", "button", "Cancel dictation"));
                controls.Add(new("transcribe", "button", "Stop dictation"));
                return controls;
            }
            controls.AddRange([
                new("editor", "composer", ChatGpt ? "Ask ChatGPT" : "Work with Codex"),
                new("model", "button", ChatGpt ? "Select ChatGPT model" : Model + " \u00a0 High"),
                new("label", "description", Model),
                new("mic", "button", "Dictate"),
                new("send", "button", "Send")
            ]);
            if (Menu == "root") controls.Add(new("select", "menuitem", "Select model"));
            if (Menu == "choices")
            {
                controls.Add(new("a", "menuitemradio", "GPT-A", Current: Model == "GPT-A"));
                controls.Add(new("b", "menuitemradio", "GPT-B", Current: Model == "GPT-B"));
                controls.Add(new("disabled", "menuitemradio", "Unavailable", Enabled: false));
                controls.Add(new("reset", "menuitem", "Reset to default"));
            }
            return controls;
        }

        public void Invoke(string id)
        {
            Actions.Add(id);
            if (FailDismiss && id == "model" && Menu == "choices") throw new InvalidOperationException();
            switch (id)
            {
                case "model": Menu = Menu.Length > 0 ? "" : ChatGpt ? "choices" : "root"; break;
                case "select": Menu = "choices"; break;
                case "b": Model = "GPT-B"; Menu = ""; break;
                case "mic": Recording = true; break;
                case "cancel": Recording = false; break;
                case "transcribe": Recording = false; DraftText = "测试 dictation"; break;
                default: throw new InvalidOperationException();
            }
        }

        public void ClearTranscript(string editorId, string transcript)
        {
            Assert.Equal(DraftText, transcript);
            _clearPending = true;
        }

        public string Draft(string editorId)
        {
            var previous = DraftText;
            if (_clearPending) { DraftText = ""; _clearPending = false; }
            return previous;
        }
        public Task SetDraftAsync(string editorId, string text, CancellationToken token) => throw new InvalidOperationException();
        public void Show() => throw new InvalidOperationException();
    }

    private static async Task<string> Connect(DesktopChatBackend chat)
    {
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) ready.TrySetResult(session.Id); };
        chat.Start();
        return await ready.Task.WaitAsync(Limit);
    }

    [Fact]
    public async Task ConnectionStateSurvivesOpeningSettingsAndReportsReconnectFailure()
    {
        var window = new Desktop();
        await using var chat = new DesktopChatBackend(window);
        Assert.False(chat.Connection.Connected);
        await Connect(chat);
        Assert.True(chat.Connection.Connected);
        Assert.Equal("Codex · Test", chat.Connection.Detail);
        window.Disconnected = true;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.OpeningFailed += _ => failed.TrySetResult();
        chat.RequestReconnect();
        await failed.Task.WaitAsync(Limit);
        Assert.False(chat.Connection.Connected);
        Assert.False(chat.Connection.Connecting);
        Assert.Contains("reconnect", chat.Connection.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoosesAvailableModelsInEitherMenuAndRefusesStaleTargets(bool chatGpt)
    {
        var window = new Desktop { ChatGpt = chatGpt };
        await using var chat = new DesktopChatBackend(window);
        var id = await Connect(chat);
        var loaded = new TaskCompletionSource<ModelPickerState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ModelStateChanged += (_, state) => { if (state.Models.Count > 0) loaded.TrySetResult(state); };
        chat.ModelSelected += (ok, _) => changed.TrySetResult(ok);
        chat.RequestModelOptions(id);
        var options = await loaded.Task.WaitAsync(Limit);
        Assert.Equal("GPT-A", options.SelectedModelId);
        Assert.Equal(["GPT-A", "GPT-B"], options.Models.Select(m => m.Id));
        chat.RequestSelectModel(id, "GPT-B", "");
        Assert.True(await changed.Task.WaitAsync(Limit));
        Assert.Equal("GPT-B", window.Model);
        Assert.Equal("", window.Menu);
        var actions = window.Actions.Count;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Title = "Other";
        chat.RequestSelectModel(id, "GPT-A", "");
        Assert.False(await changed.Task.WaitAsync(Limit));
        Assert.Equal(actions, window.Actions.Count);
    }

    [Fact]
    public async Task MenuDismissalFailureDoesNotReportAnErrorAfterPublishingModels()
    {
        var window = new Desktop { FailDismiss = true };
        await using var chat = new DesktopChatBackend(window);
        var id = await Connect(chat);
        var errors = new List<string>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ModelSelected += (ok, message) => { if (!ok) errors.Add(message); };
        chat.ProjectsLoaded += (_, _, _) => finished.TrySetResult();
        chat.RequestModelOptions(id);
        chat.RequestProjects(id); // Runs after menu cleanup on the same worker.
        await finished.Task.WaitAsync(Limit);
        Assert.Equal(["model", "select", "model"], window.Actions);
        Assert.Equal(2, chat.Models.Models.Count);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("cancel")]
    [InlineData("draft")]
    [InlineData("changed")]
    public async Task NativeDictationIsScopedToOneComposerAndNeverInvokesSend(string scenario)
    {
        var window = new Desktop();
        await using var chat = new DesktopChatBackend(window);
        var id = await Connect(chat);
        window.DraftText = scenario == "draft" ? "unsent" : "";
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<(bool Success, string Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.DictationStarted += (ok, _) => started.TrySetResult(ok);
        chat.DictationFinished += (ok, text, _) => result.TrySetResult((ok, text));
        using var cancel = chat.RequestStartDictation(id, null);
        if (scenario == "draft")
        {
            Assert.False(await started.Task.WaitAsync(Limit));
            Assert.Equal("unsent", window.DraftText);
            Assert.Empty(window.Actions);
            return;
        }
        Assert.True(await started.Task.WaitAsync(Limit));
        if (scenario == "changed") window.Title = "Other";
        if (scenario == "cancel") chat.RequestCancelDictation(id);
        else chat.RequestFinishDictation(id);
        var (ok, text) = await result.Task.WaitAsync(Limit);
        Assert.Equal(scenario != "changed", ok);
        Assert.Equal(scenario == "finish" ? "测试 dictation" : "", text);
        Assert.Equal("", window.DraftText);
        Assert.DoesNotContain("send", window.Actions);
        if (scenario == "changed") Assert.Equal(["mic"], window.Actions);
        else Assert.False(window.Recording);
    }
}
