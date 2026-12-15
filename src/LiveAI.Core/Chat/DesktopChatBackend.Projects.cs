using System.Text.Json;

namespace LiveAI.Core.Chat;

public sealed partial class DesktopChatBackend
{
    public event Action<string, IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    public event Action<string, string>? ConversationTitleChanged;
    private IReadOnlyList<ChatProject> _projects = [];

    private static List<ChatProject> ToolProjects(JsonElement result) =>
        result.Items("projects").Where(p => p.Str("projectId").Length > 0 && p.Str("label").Length > 0 &&
            (p.Str("projectKind") == "chatgpt" || (p.Str("projectKind") == "local" && p.Str("hostId", "local") == "local")))
            .Select(p => new ChatProject(p.Str("projectId"), p.Str("label"),
                p.Str("projectKind") == "chatgpt" ? "ChatGPT" : "Codex")).Distinct().ToList();

    public void RequestProjects(string sessionId) => _queue.Writer.TryWrite(async () =>
    {
        try
        {
            if (sessionId != _sessionId) throw new ChatError(Changed);
            var projects = new List<ChatProject>();
            if (_tools != null)
            {
                try { projects = ToolProjects(await _tools.CallAsync("list_projects", new { }, _shutdown.Token)); }
                catch (Exception) when (!_shutdown.IsCancellationRequested) { /* Use the accessible sidebar. */ }
            }
            var visible = TryRead();
            if (projects.Count == 0 && visible != null) visible = await RevealProjectsAsync(visible);
            if (visible is { } page)
                foreach (var action in page.Chats)
                    if (action.Scope is { } project && !projects.Any(p => SameProjectName(p, project)))
                        projects.Add(project);
            _projects = projects;
            ProjectsLoaded?.Invoke(sessionId, projects, projects.Count > 0 ? "" : "Expand the desktop sidebar and try again.");
        }
        catch (Exception error) { ProjectsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
    });

    private static bool SameProjectName(ChatProject left, ChatProject? right) =>
        left.Name == right?.Name && left.Source == right.Source;

    public void OpenProjectChat(string sessionId, ChatProject project) => Navigate(sessionId, null, project);

    // Only expand project lists in response to a project picker action.
    private async Task<DesktopChatPage> RevealProjectsAsync(DesktopChatPage page, ChatProject? project = null)
    {
        foreach (var section in page.CollapsedSections.ToArray())
        {
            if (project != null && page.Chats.Any(c => c.StartsChat && SameProjectName(project, c.Scope))) break;
            if (!page.CollapsedSections.Any(n => n.Id == section.Id)) continue;
            window.Invoke(section.Id);
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(150, _shutdown.Token);
                var latest = Read() ?? throw new ChatError(Unavailable);
                if (latest.Editor != page.Editor || latest.Title != page.Title) throw new ChatError(Changed);
                page = latest;
                if (!page.CollapsedSections.Any(n => n.Id == section.Id)) break;
            }
        }
        return page;
    }

    private async Task<List<RecentChat>> SidebarChatsAsync(string session, ChatProject? project)
    {
        var page = Current(session);
        if (project == null) return page.Chats;
        page = await RevealProjectsAsync(page, project);
        if (page.Chats.Any(c => !c.StartsChat && SameProjectName(project, c.Scope))) return page.Chats;
        var action = ProjectAction(page, project);
        if (page.CollapsedProjects.TryGetValue(action.Target, out var row))
        {
            window.Invoke(row);
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(150, _shutdown.Token);
                page = Current(session);
                if (page.Chats.Any(c => !c.StartsChat && SameProjectName(project, c.Scope))) break;
            }
        }
        return page.Chats;
    }

    private RecentChat ProjectAction(DesktopChatPage page, ChatProject project)
    {
        // Never pick the first of two same-name targets or fall back to a general chat.
        var matches = page.Chats.Where(c => c.StartsChat && SameProjectName(project, c.Scope)).ToList();
        if (matches.Count != 1 || _projects.Count(p => SameProjectName(project, p)) > 1)
            throw new ChatError("Expand the selected project in Codex Desktop and try again.");
        return matches[0];
    }
}
