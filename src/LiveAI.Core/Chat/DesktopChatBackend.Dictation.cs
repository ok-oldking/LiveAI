namespace LiveAI.Core.Chat;

public sealed partial class DesktopChatBackend
{
    private const string DictationUnavailable = "Check microphone access and the Dictate button in Codex Desktop.";
    private const string Cancelled = "Dictation cancelled";
    private sealed record Recording(string Session, TaskCompletionSource<bool> End);
    private Recording? _recording;
    public event Action<bool, string>? DictationStarted;
    public event Action<bool, string, string>? DictationFinished;

    public CancellationTokenSource RequestStartDictation(string sessionId, byte[]? screenshotWebp)
    {
        var cancel = new CancellationTokenSource();
        var recording = new Recording(sessionId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            if (_recording != null || _turn != null || window is not IDesktopDictationWindow)
            {
                DictationStarted?.Invoke(false, Busy);
                return cancel;
            }
            _recording = recording;
        }
        cancel.Token.Register(() => recording.End.TrySetResult(false));
        _queue.Writer.TryWrite(() => RecordAsync(recording, cancel.Token));
        return cancel;
    }

    private void CancelRecording()
    {
        lock (_gate) _recording?.End.TrySetResult(false);
    }

    public void RequestFinishDictation(string sessionId) => EndRecording(sessionId, true);
    public void RequestCancelDictation(string sessionId) => EndRecording(sessionId, false);

    private void EndRecording(string sessionId, bool transcribe)
    {
        lock (_gate)
        {
            if (_recording?.Session == sessionId) _recording.End.TrySetResult(transcribe);
        }
    }

    private static DesktopControl? RecordingControl(IReadOnlyList<DesktopControl> tree, bool stop) =>
        tree.SkipWhile(n => n.Role != "main").SingleOrDefault(n => n.Enabled && n.Role == "button" &&
            (stop ? n.Name is "Stop dictation" or "停止听写" :
                n.Name is "Cancel dictation" or "取消听写" or "Starting dictation; click to cancel" or "正在启动听写，点击取消"));

    private async Task RecordAsync(Recording recording, CancellationToken cancel)
    {
        bool listening = false, invoked = false;
        string? cancelId = null;
        string? document = null;
        string? failure = null;
        string transcript = "";
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token);
            var page = await VisibleChatAsync(recording.Session, startup.Token);
            if (page.Stop != null) throw new ChatError(Busy);
            if (page.HasAttachments || !string.IsNullOrWhiteSpace(window.Draft(page.Editor))) throw new ChatError(Draft);
            if (page.Dictate == null) throw new ChatError(DictationUnavailable);
            var tree = window.Read();
            document = tree.FirstOrDefault(n => n.Role == "document")?.Name;
            if (DesktopChatPage.Parse(tree)?.Dictate != page.Dictate || RecordingControl(tree, false) != null)
                throw new ChatError(Changed);
            if (recording.End.Task.IsCompleted || startup.IsCancellationRequested) return;
            window.Invoke(page.Dictate);
            invoked = true;
            // Recording can temporarily replace the entire editor. Only act on
            // the named dictation controls, never the regular Stop or Send.
            for (int attempt = 0; attempt < 100; attempt++)
            {
                await Task.Delay(120);
                tree = window.Read();
                if (tree.FirstOrDefault(n => n.Role == "document")?.Name != document) throw new ChatError(Changed);
                if (RecordingControl(tree, false) is not { } discard) continue;
                if (recording.End.Task.IsCompleted || startup.IsCancellationRequested) return;
                if (RecordingControl(tree, true) == null) continue;
                cancelId = discard.Id;
                listening = true;
                DictationStarted?.Invoke(true, "Listening… release to send");
                break;
            }
            if (!listening) throw new ChatError(DictationUnavailable);
            if (!await recording.End.Task.WaitAsync(TimeSpan.FromMinutes(5), startup.Token)) return;
            tree = window.Read();
            if (tree.FirstOrDefault(n => n.Role == "document")?.Name != document ||
                RecordingControl(tree, false)?.Id != cancelId || RecordingControl(tree, true) is not { } stop)
                throw new ChatError(Changed);
            window.Invoke(stop.Id);
            invoked = false;
            string last = "";
            for (int i = 0; i < 160; i++)
            {
                await Task.Delay(200, _shutdown.Token);
                var current = Read();
                if (current == null) continue;
                if (current.Title != page.Title || current.Mode != page.Mode || current.LastUserId != page.LastUserId ||
                    current.NeedsInput || current.HasAttachments) throw new ChatError(Changed);
                if (current.Dictate == null) continue;
                _target = current;
                var draft = window.Draft(current.Editor);
                if (string.IsNullOrWhiteSpace(draft) || draft != last) { last = draft; continue; }
                ((IDesktopDictationWindow)window).ClearTranscript(current.Editor, draft);
                // Electron applies SetValue asynchronously. Let the composer clear
                // before the hold-to-send path checks it for an existing draft.
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    await Task.Delay(100, _shutdown.Token);
                    var cleared = Current(recording.Session);
                    if (cleared.NeedsInput || cleared.HasAttachments || cleared.LastUserId != page.LastUserId)
                        throw new ChatError(Changed);
                    var value = window.Draft(cleared.Editor);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        transcript = draft.Trim();
                        return;
                    }
                    if (value != draft) throw new ChatError(Draft);
                }
                throw new ChatError(Draft);
            }
            throw new ChatError("Nothing was heard");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested || _shutdown.IsCancellationRequested) { }
        catch (Exception error) { failure = error is ChatError ? error.Message : DictationUnavailable; }
        finally
        {
            if (invoked)
            {
                try
                {
                    var tree = window.Read();
                    if (tree.FirstOrDefault(n => n.Role == "document")?.Name == document &&
                        RecordingControl(tree, false) is { } discard && (cancelId == null || discard.Id == cancelId))
                        window.Invoke(discard.Id);
                    else failure = DictationUnavailable;
                }
                catch (Exception) { failure = DictationUnavailable; }
            }
            lock (_gate) _recording = null;
            if (!listening && failure != null) DictationStarted?.Invoke(false, failure);
            else DictationFinished?.Invoke(failure == null, transcript, failure ?? (transcript.Length == 0 ? Cancelled : ""));
        }
    }
}
