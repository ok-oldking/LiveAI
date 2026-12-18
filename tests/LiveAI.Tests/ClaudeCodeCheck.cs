using System.Threading.Channels;
using LiveAI.Core.Chat;

namespace LiveAI.Tests;

/// <summary>Opt in with the UUID of a dedicated local Claude Code test session.</summary>
public class ClaudeCodeCheck
{
    [SkippableFact]
    public async Task ResumesALocalProjectChatWithAnImageAndFollowUp()
    {
        var id = Environment.GetEnvironmentVariable("LIVEAI_CLAUDE_TEST_CHAT");
        Skip.If(!Guid.TryParse(id, out _));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var backend = new ClaudeCodeBackend { RestoreChat = id! };
        var opened = Channel.CreateUnbounded<ChatSession>();
        var replies = Channel.CreateUnbounded<string>();
        var projects = new TaskCompletionSource<IReadOnlyList<ChatProject>>();
        var chats = new TaskCompletionSource<IReadOnlyList<RecentChat>>();
        backend.OpeningFailed += error => opened.Writer.TryComplete(new Exception(error));
        backend.SessionChanged += s => { if (s != null) opened.Writer.TryWrite(s); };
        backend.ProjectsLoaded += (_, list, _) => projects.TrySetResult(list);
        backend.RecentChatsLoaded += (_, list, _) => chats.TrySetResult(list);
        string reply = "";
        backend.SendFinished += (ok, _, error) => { if (!ok) replies.Writer.TryComplete(new Exception(error)); };
        backend.ResponseChanged += (_, text) => reply = text;
        backend.ResponseFinished += (ok, error) =>
        {
            if (ok) replies.Writer.TryWrite(reply);
            else replies.Writer.TryComplete(new Exception(error));
        };
        backend.Start();
        var session = await opened.Reader.ReadAsync(token);
        backend.RequestProjects(session.Id);
        Assert.NotNull(session.Project);
        Assert.Contains(session.Project, await projects.Task.WaitAsync(token));
        backend.RequestRecentChats(session.Id, session.Project);
        var current = Assert.Single(await chats.Task.WaitAsync(token), c => c.IsCurrent);
        Assert.Equal(id, current.Target);
        backend.OpenRecentChat(session.Id, current);
        session = await opened.Reader.ReadAsync(token);
        var marker = $"PINE-{Random.Shared.Next(10000, 99999)}";
        var green = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4TBYAAAAvf8AfAAfQ/4j+hwFICP//KxH9T/0D");
        backend.RequestSend(new(session.Id, $"Remember {marker}. Reply only with the English name of this image's color.", [green]));
        Assert.Contains("green", await replies.Reader.ReadAsync(token), StringComparison.OrdinalIgnoreCase);
        backend.RequestSend(new(session.Id, "Reply only with the PINE code from the preceding prompt.", []));
        Assert.Contains(marker, await replies.Reader.ReadAsync(token));
        backend.RequestReconnect();
        var restored = await opened.Reader.ReadAsync(token);
        Assert.Equal(session.Project, restored.Project);
        Assert.Contains(marker, restored.History![^1].Text);
    }
}
