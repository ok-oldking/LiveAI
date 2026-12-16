using LiveAI.Core.Chat;
using Xunit.Abstractions;

namespace LiveAI.Tests;

/// <summary>
/// Sends one message to a real local Codex chat through <c>codex app-server</c>.
/// Set LIVEAI_CODEX_APP_THREAD to the ID of a throwaway chat, or LIVEAI_CODEX_APP_PROJECT
/// to a project folder to start a new chat there.
/// </summary>
public class CodexAppServerCheck(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    [SkippableFact]
    public async Task SendsToARealCodexChat()
    {
        var threadId = Environment.GetEnvironmentVariable("LIVEAI_CODEX_APP_THREAD");
        Skip.If(string.IsNullOrWhiteSpace(threadId));
        await CheckAsync((chat, sessionId) => chat.OpenRecentChat(sessionId, new RecentChat("", threadId, [], false)));
    }

    [SkippableFact]
    public async Task StartsARealCodexChat()
    {
        var folder = Environment.GetEnvironmentVariable("LIVEAI_CODEX_APP_PROJECT");
        Skip.If(string.IsNullOrWhiteSpace(folder));
        await CheckAsync((chat, sessionId) =>
            chat.OpenProjectChat(sessionId, new ChatProject(folder, Path.GetFileName(folder.TrimEnd('\\')), "Codex")));
    }

    private async Task CheckAsync(Action<CodexAppServerBackend, string> open)
    {
        await using var chat = new CodexAppServerBackend();
        var sessions = new List<ChatSession>();
        var opened = new SemaphoreSlim(0);
        chat.SessionChanged += session => { if (session != null) { lock (sessions) sessions.Add(session); opened.Release(); } };
        chat.OpeningFailed += message => output.WriteLine($"Failed: {message}");
        chat.Start();
        Assert.True(await opened.WaitAsync(Timeout));
        open(chat, sessions[^1].Id);
        Assert.True(await opened.WaitAsync(Timeout));
        var session = sessions[^1];
        output.WriteLine($"Opened {session.Title} with {session.History?.Count} messages");

        var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
        chat.ResponseChanged += (status, text) => { if (text.Length > 0) reply = text; };
        chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
        var started = DateTime.UtcNow;
        var word = $"LIVEAI-{Random.Shared.Next(1000, 9999)}";
        chat.RequestSend(new ChatRequest(session.Id, $"LiveAI app-server backend check. Reply with exactly: {word}", []));
        var (success, message) = await done.Task.WaitAsync(Timeout);
        output.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds:F1}s success={success} message={message} reply={reply}");
        Assert.True(success, message);
        Assert.Contains(word, reply);
    }
}
