using System.Text.Json;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

public sealed partial class DesktopChatBackend
{
    private const string ChooseChat = "Select a chat in Recent chats.";
    private const string ToolError = "Codex app tools disconnected. Check the conversation before retrying.";
    private const string OpenForImages = "Open the selected chat in Codex Desktop and reconnect to send images.";
    private readonly ICodexAppTools? _tools;
    private readonly Dictionary<string, ToolChat> _chats = [];
    private ToolChat? _selected;

    internal DesktopChatBackend(IDesktopChatWindow window, ICodexAppTools? tools) : this(window) => _tools = tools;

    public static DesktopChatBackend Create(IDesktopChatWindow window)
    {
        try { return new DesktopChatBackend(window, CodexAppTools.Discover()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Codex app tools discovery failed. Using the desktop window.");
            return new DesktopChatBackend(window);
        }
    }

    private sealed record ToolChat(string Id, string Kind, string Title, string Project)
    {
        public string Key => $"mcp:{Kind}:{Id}";
        public string Mode => Kind == "chatgpt" ? "ChatGPT" : "Codex";
        public string Label => $"MCP · {Mode} · {Title}";
        public Dictionary<string, object> Arguments()
        {
            var args = new Dictionary<string, object> { ["threadId"] = Id };
            if (Kind == "codex") args["hostId"] = "local";
            return args;
        }
    }

    private async Task<bool> RefreshToolsAsync()
    {
        if (_tools == null) return false;
        var token = _shutdown.Token;
        try
        {
            var projects = await _tools.CallAsync("list_projects", new { }, token);
            var threads = new Dictionary<string, ToolChat>();
            foreach (var source in new[] { "chatgpt", "codex" })
            {
                var args = new Dictionary<string, object> { ["mode"] = "history", ["source"] = source, ["limit"] = 50 };
                if (source == "codex") args["hostId"] = "local";
                var list = await _tools.CallAsync("list_threads", args, token);
                foreach (var item in list.Items("threads"))
                {
                    var id = item.Str("id");
                    if (id.Length == 0 || item.Str("kind") != source ||
                        (source == "codex" && item.Str("hostId") != "local")) continue;
                    var project = projects.Items("projects").FirstOrDefault(p =>
                        p.Str("projectKind") == (source == "codex" ? "local" : "chatgpt") &&
                        p.Str("projectId") == item.Str("projectId") && item.Str("projectId").Length > 0);
                    var chat = new ToolChat(id, source, item.Str("title", id), project.Str("label"));
                    threads[chat.Key] = chat;
                }
            }
            _chats.Clear();
            foreach (var pair in threads) _chats.Add(pair.Key, pair.Value);
            return _chats.Count != 0;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log.Warning($"Cannot list Codex app chats ({error.GetType().Name}).");
            return false;
        }
    }

    private sealed record ToolHistory(string Turn, string Status, bool Idle, List<ChatMessage> Messages,
        string Question, string Answer);

    private async Task<ToolHistory> ReadToolAsync(ToolChat chat, CancellationToken token, int limit = 10)
    {
        var args = chat.Arguments();
        args["turnLimit"] = limit;
        args["includeTurns"] = true;
        args["includeOutputs"] = false;
        args["itemLimit"] = 100;
        args["maxOutputCharsPerItem"] = 20000;
        var result = await _tools!.CallAsync("read_thread", args, token);
        var thread = result.Prop("thread");
        if (thread.Str("id") != chat.Id || thread.Str("kind") != chat.Kind) throw new ChatError(Changed);
        var turns = result.Items("turns");
        if (result.Prop("page").Str("order") == "newest_first") turns = turns.Reverse();
        JsonElement latest = default;
        var history = new List<ChatMessage>();
        string question = "", answer = "";
        foreach (var turn in turns)
        {
            latest = turn;
            question = answer = "";
            foreach (var item in turn.Items("items"))
            {
                if (item.Str("type") == "userMessage")
                {
                    question = string.Join("\n", item.Items("content").Where(c => c.Str("type") == "text").Select(c => c.Str("text")));
                    if (question.Length > 0) history.Add(new ChatMessage("user", question));
                }
                else if (item.Str("type") == "agentMessage" && item.Str("text").Length > 0)
                {
                    answer = item.Str("text");
                    history.Add(new ChatMessage("assistant", answer));
                }
            }
        }
        return new ToolHistory(latest.Str("id"), latest.Str("status"), thread.Prop("status").Str("type") == "idle",
            history, question, answer);
    }

    private static bool MatchesHistory(DesktopChatPage page, ToolChat chat, ToolHistory history)
    {
        if (page.Mode != chat.Mode || page.Title != chat.Title || history.Question.Length == 0 || history.Answer.Length == 0 ||
            page.Messages.LastOrDefault() is not { IsUser: false } reply ||
            page.Messages.LastOrDefault(m => m.IsUser) is not { } question) return false;
        var visible = Normalize(question.Text);
        var expected = Normalize(history.Question);
        return visible.Length > 0 && Normalize(reply.Text) == Normalize(history.Answer) &&
            (expected == visible || expected.StartsWith(visible + "\n\n[User attached ", StringComparison.Ordinal));
    }

    private ToolChat? IdentifyVisible(DesktopChatPage page)
    {
        var active = page.Chats.FirstOrDefault(c => c.IsCurrent && c.Title == page.Title);
        var matches = _chats.Values.Where(c => c.Mode == page.Mode && c.Title == page.Title &&
            (active == null || active.Project == c.Project)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private async Task<ToolChat?> MatchActiveAsync(DesktopChatPage page)
    {
        var candidate = IdentifyVisible(page);
        if (candidate == null) return null;
        try
        {
            var history = await ReadToolAsync(candidate, _shutdown.Token, 1);
            if (MatchesHistory(page, candidate, history)) return candidate;
        }
        catch (Exception) when (!_shutdown.IsCancellationRequested)
        {
            Log.Warning("Could not verify the current Codex app thread.");
        }
        return null;
    }

    private async Task SendToolAsync(ToolChat chat, ChatRequest request, CancellationToken token)
    {
        bool attempted = false;
        try
        {
            var before = await ReadToolAsync(chat, token, 1);
            if (!before.Idle) throw new ChatError(Busy);
            // ChatGPT history may lag the window. Only observe an already open,
            // independently verified chat. Never navigate or send via the UI here.
            var visible = chat.Kind == "chatgpt" ? TryRead() : null;
            if (visible != null && (IdentifyVisible(visible)?.Key != chat.Key || !MatchesHistory(visible, chat, before)))
                visible = null;
            var args = chat.Arguments();
            args["prompt"] = request.Text;
            if (chat.Kind == "codex" && _sendModel != null) args["model"] = _sendModel;
            token.ThrowIfCancellationRequested();
            attempted = true;
            var receipt = await _tools!.CallAsync("send_message_to_thread", args, token);
            if (receipt.Str("threadId") != chat.Id) throw new ChatError(ToolError);
            SendFinished?.Invoke(true, request.Text, "");
            string last = "";
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (started.Elapsed < TimeSpan.FromMinutes(10))
            {
                await Task.Delay(1000, token);
                if (visible != null && TryRead() is { } page && visible.Editor == page.Editor &&
                    page.LastUserId != null && page.LastUserId != visible.LastUserId &&
                    IdentifyVisible(page)?.Key == chat.Key && MatchesRequest(page, request) &&
                    page.ReplyComplete && page.Stop == null && page.Messages.LastOrDefault() is { IsUser: false } reply)
                {
                    ResponseChanged?.Invoke("", reply.Text);
                    ResponseFinished?.Invoke(true, "");
                    return;
                }
                var current = await ReadToolAsync(chat, token, 1);
                if (current.Turn.Length == 0 || current.Turn == before.Turn) continue;
                if (current.Question.Length == 0) continue;
                if (Normalize(current.Question) != Normalize(request.Text)) throw new ChatError(Changed);
                if (current.Answer != last)
                {
                    last = current.Answer;
                    ResponseChanged?.Invoke("", last);
                }
                if (current.Status is "failed" or "interrupted") throw new ChatError(ToolError);
                if (current.Status != "completed" || last.Length == 0) continue;
                ResponseFinished?.Invoke(true, "");
                return;
            }
            throw new ChatError("The desktop reply timed out.");
        }
        catch (Exception error)
        {
            // A lost acknowledgement can still mean the prompt was delivered.
            // Never replay a write through the window or another tool connection.
            var message = token.IsCancellationRequested ? "Stopped waiting. The desktop reply may continue." :
                error is ChatError ? error.Message : ToolError;
            if (attempted) ResponseFinished?.Invoke(false, message);
            else SendFinished?.Invoke(false, request.Text, message);
        }
    }
}
