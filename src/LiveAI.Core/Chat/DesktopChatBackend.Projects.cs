using System.Text.Json;

namespace LiveAI.Core.Chat;

public sealed partial class DesktopChatBackend
{
    public event Action<string, IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    public event Action<string, string>? ConversationTitleChanged;
    private volatile IReadOnlyList<ChatProject> _projects = [];
    private IReadOnlyList<ChatProject> _toolProjects = [];
    private long _projectsFreshUntil;
    public IReadOnlyList<ChatProject> CachedProjects => _projects;

    private void CacheProjects(DesktopChatPage? page)
    {
        var projects = _toolProjects.ToList();
        if (page != null)
            foreach (var entry in page.Chats)
                if (entry.Scope is { } project && !projects.Any(p => SameProjectName(p, project)))
                    projects.Add(project);
        _projects = projects;
        // The initial snapshot already contains expanded projects. Defer expanding
        // collapsed sections until the user actually opens the picker.
        _projectsFreshUntil = projects.Count > 0 && page?.CollapsedSections.Count is not > 0
            ? Environment.TickCount64 + 10_000 : 0;
    }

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
            if (Environment.TickCount64 < _projectsFreshUntil)
            {
                ProjectsLoaded?.Invoke(sessionId, _projects, "");
                return;
            }
            if (_tools != null)
            {
                try { _toolProjects = ToolProjects(await _tools.CallAsync("list_projects", new { }, _shutdown.Token)); }
                catch (Exception) when (!_shutdown.IsCancellationRequested) { _toolProjects = []; }
            }
            var visible = TryRead();
            if (_toolProjects.Count == 0 && visible != null) visible = await RevealProjectsAsync(visible);
            CacheProjects(visible);
            ProjectsLoaded?.Invoke(sessionId, _projects, _projects.Count > 0 ? "" : "Expand the desktop sidebar and try again.");
        }
        catch (Exception error) { ProjectsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
    });

    private static bool SameProjectName(ChatProject left, ChatProject? right) =>
        left.Name == right?.Name && left.Source == right.Source;

    public void OpenProjectChat(string sessionId, ChatProject project) => Navigate(sessionId, null, project);

    public void SwitchProject(string sessionId, ChatProject project) => Navigate(sessionId, null, project, resumeLatest: true);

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

    private async Task<DesktopChatPage> SidebarChatsAsync(string session, ChatProject? project)
    {
        var page = Current(session);
        if (project == null) return page;
        page = await RevealProjectsAsync(page, project);
        if (page.Chats.Any(c => !c.StartsChat && SameProjectName(project, c.Scope))) return page;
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
        return page;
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
