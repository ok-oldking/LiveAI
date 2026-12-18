using System.Diagnostics;
using System.Text.Json;

namespace LiveAI.Core.Chat;

internal sealed record ClaudeSession(string Id, string Title, ChatProject Project, string File, DateTime Modified);

/// <summary>Read-only view of local Claude Code transcripts. Desktop uses a different ID in its sidebar.</summary>
internal sealed class ClaudeSessions(string config, IReadOnlyList<string> desktopRoots, PromptHistory? prompts = null)
{
    public PromptHistory? Prompts => prompts;

    public static ClaudeSessions Local()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return new ClaudeSessions(config,
            ClaudeCli.DesktopHomes().Select(home => Path.Combine(home, "claude-code-sessions")).ToList(),
            new PromptHistory(Path.Combine(AppPaths.ConfigDirectory, "claude-prompts.json")));
    }

    private static IEnumerable<string> Files(string folder, string pattern, bool recursive = false) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern, new EnumerationOptions
        {
            IgnoreInaccessible = true, RecurseSubdirectories = recursive, MaxRecursionDepth = 2,
            AttributesToSkip = FileAttributes.ReparsePoint
        }) : [];

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static JsonElement ReadObject(string path)
    {
        try
        {
            using var file = Open(path);
            return JsonSerializer.Deserialize<JsonElement>(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return default; }
    }

    public bool Busy(string id)
    {
        foreach (var file in Files(Path.Combine(config, "sessions"), "*.json"))
        {
            var state = ReadObject(file);
            if (state.Str("sessionId") != id || state.Str("status") is "idle" or "" or "stopped") continue;
            if (!int.TryParse(state.Str("pid"), out var pid)) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited) return true;
            }
            catch (ArgumentException) { } // Stale session registration.
        }
        return false;
    }

    public List<ClaudeSession> List(CancellationToken token)
    {
        var desktop = new Dictionary<string, (string Cwd, string Title, bool Archived)>();
        foreach (var folder in desktopRoots)
        foreach (var path in Files(folder, "*.json", recursive: true))
        {
            token.ThrowIfCancellationRequested();
            var info = ReadObject(path);
            if (Guid.TryParseExact(info.Str("cliSessionId"), "D", out var id))
                desktop[id.ToString()] = (info.Str("cwd"), info.Str("title"), info.Bool("isArchived"));
        }

        var sessions = new List<ClaudeSession>();
        var projects = Path.Combine(config, "projects");
        if (!Directory.Exists(projects)) return sessions;
        foreach (var folder in Directory.EnumerateDirectories(projects, "*", new EnumerationOptions()))
        foreach (var file in Files(folder, "*.jsonl")) // Exclude nested subagent transcripts.
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            var (cwd, title, archived) = desktop.GetValueOrDefault(id);
            if (archived) continue;
            try
            {
                if (string.IsNullOrWhiteSpace(cwd) || string.IsNullOrWhiteSpace(title))
                {
                    // Claude writes terminal renames near the end. Keep browsing independent of transcript size.
                    if (string.IsNullOrWhiteSpace(title))
                        title = Rows(file, token, tail: true).LastOrDefault(row => row.Str("type") == "custom-title"
                            && row.Str("sessionId") == id).Str("customTitle");
                    foreach (var row in Rows(file, token, headerOnly: true))
                    {
                        if (row.Str("sessionId") != id || row.Bool("isSidechain")) continue;
                        if (string.IsNullOrWhiteSpace(cwd)) cwd = row.Str("cwd");
                        if (string.IsNullOrWhiteSpace(title) && row.Str("type") == "user")
                        {
                            var text = VisibleText(row);
                            if (prompts?.Contains(id, text) != true) title = Preview(text);
                        }
                        if (!string.IsNullOrWhiteSpace(cwd) && !string.IsNullOrWhiteSpace(title)) break;
                    }
                }
                if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd)) continue;
                cwd = Path.TrimEndingDirectorySeparator(cwd);
                var name = Path.GetFileName(cwd);
                var project = new ChatProject(cwd, name.Length == 0 ? cwd : name, "Claude Code");
                sessions.Add(new ClaudeSession(id, string.IsNullOrWhiteSpace(title) ? id : title,
                    project, file, File.GetLastWriteTimeUtc(file)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return sessions.OrderByDescending(s => s.Modified).DistinctBy(s => s.Id).ToList();
    }

    public static string Preview(string text)
    {
        var line = text.Trim().ReplaceLineEndings(" ");
        return line.Length > 60 ? line[..57] + "…" : line;
    }

    private static IEnumerable<JsonElement> Rows(string path, CancellationToken token, bool headerOnly = false, bool tail = false)
    {
        using var file = Open(path);
        if (tail && file.Length > 16 * 1024) file.Seek(-16 * 1024, SeekOrigin.End);
        using var reader = new StreamReader(file);
        while ((!headerOnly || file.Position < 256 * 1024) && reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (tail && !line.Contains("customTitle", StringComparison.Ordinal)) continue;
            JsonElement row;
            try { row = JsonSerializer.Deserialize<JsonElement>(line); }
            catch (JsonException) { continue; } // Another process may still be writing the last row.
            yield return row;
        }
    }

    private static string VisibleText(JsonElement row)
    {
        if (row.Bool("isMeta") || row.Bool("isCompactSummary")) return "";
        var content = row.Prop("message").Prop("content");
        IEnumerable<string> parts = content.ValueKind == JsonValueKind.String ? [content.GetString()!]
            : content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"));
        return string.Join("\n", parts.Where(p => !p.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal))).Trim();
    }

    // Follow the current branch, ignoring abandoned responses, tool results and private thinking.
    public static IReadOnlyList<ChatMessage> History(ClaudeSession session, CancellationToken token)
    {
        var nodes = new Dictionary<string, (string Parent, ChatMessage? Message)>();
        string last = "";
        foreach (var row in Rows(session.File, token))
        {
            if (row.Str("sessionId") != session.Id || row.Bool("isSidechain") || row.Str("uuid") is not { Length: > 0 } id) continue;
            var role = row.Str("type");
            var text = role is "assistant" or "user" ? VisibleText(row) : "";
            nodes[id] = (row.Str("parentUuid"), text.Length == 0 ? null : new ChatMessage(role, text));
            if (text.Length > 0) last = id;
        }
        var messages = new List<ChatMessage>();
        var turns = 0;
        while (nodes.Remove(last, out var node))
        {
            last = node.Parent;
            if (node.Message is not { } message) continue;
            if (!message.IsUser && messages.LastOrDefault() is { IsUser: false }) continue;
            messages.Add(CodexReply.Format(message));
            if (message.IsUser && ++turns == 10) break;
        }
        messages.Reverse();
        return messages;
    }
}
