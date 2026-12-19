using LiveAI.Core.Chat;
using Xunit.Abstractions;

namespace LiveAI.Tests;

/// <summary>
/// Sends one message to a real local Codex chat through <c>codex app-server</c>.
/// Set LIVEAI_CODEX_APP_THREAD to the ID of a throwaway chat, or LIVEAI_CODEX_LOCAL_PROJECT=1
/// to start a chat in a local LiveAI test project.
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
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_CODEX_LOCAL_PROJECT") != "1");
        await CheckAsync((chat, _) =>
        {
            chat.OpeningPrompt = new("test", "Test", "Reply concisely.");
            chat.OpenChat(chat.ProviderId);
        });
    }

    private async Task CheckAsync(Action<CodexAppServerBackend, string> open)
    {
        await using var chat = new CodexAppServerBackend();
        var sessions = new List<ChatSession>();
        var opened = new SemaphoreSlim(0);
        chat.SessionChanged += session => { if (session != null) { lock (sessions) sessions.Add(session); opened.Release(); } };
        string? failure = null;
        chat.OpeningFailed += message => { failure = message; opened.Release(); };
        chat.Start();
        Assert.True(await opened.WaitAsync(Timeout));
        Assert.Null(failure);
        open(chat, sessions[^1].Id);
        Assert.True(await opened.WaitAsync(Timeout));
        Assert.Null(failure);
        var session = sessions[^1];
        if (chat.OpeningPrompt != null) Assert.Equal(chat.LiveAIProject(), session.Project);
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
