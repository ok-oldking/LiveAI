using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Workspaces managed by the CLI providers.</summary>
public static class LocalProjects
{
    private static string Root => Path.GetFullPath(Path.Combine(AppPaths.ConfigDirectory, "projects"));

    /// <summary>Get a project for OpenProjectChat, even before the provider has saved its first chat.</summary>
    public static ChatProject LiveAIProject(this ILocalChatBackend backend) =>
        backend.LiveAIProject(backend.OpeningPrompt);

    public static ChatProject LiveAIProject(this ILocalChatBackend backend, ChatPrompt? prompt)
    {
        var name = backend.ProviderId == CodexAppServerBackend.Id ? "LiveAI - " + FolderName(prompt?.Name ?? "None")
            : HasInstructions(prompt) ? "liveai-" + FolderName(prompt.Name) : "LiveAI";
        return new(Path.Combine(Root, name), name, backend.DisplayName(backend.ProviderId));
    }

    internal static bool HasInstructions([NotNullWhen(true)] ChatPrompt? prompt) =>
        prompt is { IsNone: false } && !string.IsNullOrWhiteSpace(prompt.Text);

    // A blank project opened from the picker stays silent until the first question.
    internal static ChatPrompt? PromptForDraft(this ILocalChatBackend backend, ChatProject? project)
    {
        var prompt = backend.OpeningPrompt;
        return project == null || project == backend.LiveAIProject(prompt) ? prompt : null;
    }

    private static string FolderName(string name)
    {
        name = name.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (safe.Length is > 0 and <= 80 && safe == name) return name;
        // Keep distinct names even if they contain different forbidden characters.
        if (safe.Length > 70) safe = safe[..(char.IsHighSurrogate(safe[69]) ? 69 : 70)];
        return $"{safe}-{Fingerprint(name)[..10]}";
    }

    internal static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool IsManaged(ChatProject project)
    {
        var folder = Path.TrimEndingDirectorySeparator(project.Id);
        var name = Path.GetFileName(folder);
        return string.Equals(Path.GetDirectoryName(folder), Root, StringComparison.OrdinalIgnoreCase)
            && (name.Equals("LiveAI", StringComparison.OrdinalIgnoreCase) || name.StartsWith("liveai-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LiveAI - ", StringComparison.OrdinalIgnoreCase));
    }

    internal static ChatProject ForNewChat(this ILocalChatBackend backend, ChatProject? project, ChatPrompt? prompt)
    {
        if (project == null || (IsManaged(project) && HasInstructions(prompt)))
            project = backend.LiveAIProject(prompt);
        EnsureWorkspace(project);
        return project;
    }

    public static IReadOnlyList<ChatProject> WithLiveAI(this ILocalChatBackend backend, IEnumerable<ChatProject> saved) =>
        saved.Prepend(backend.LiveAIProject())
            .DistinctBy(p => Path.TrimEndingDirectorySeparator(p.Id), StringComparer.OrdinalIgnoreCase).ToList();

    internal static void EnsureWorkspace(ChatProject project)
    {
        // Only create LiveAI's own folder. Never recreate a missing user project.
        if (IsManaged(project)) Directory.CreateDirectory(project.Id);
    }
}
