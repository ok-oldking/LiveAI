namespace LiveAI.Core.Chat;

/// <summary>The two CLI providers share a workspace folder, each with its own sessions.</summary>
public static class LocalProjects
{
    private static string Folder => Path.GetFullPath(Path.Combine(AppPaths.ConfigDirectory, "projects", "LiveAI"));

    /// <summary>Get a project for OpenProjectChat, even before the provider has saved its first chat.</summary>
    public static ChatProject LiveAIProject(this ILocalChatBackend backend) =>
        new(Folder, "LiveAI", backend.DisplayName(backend.ProviderId));

    internal static IReadOnlyList<ChatProject> WithLiveAI(this ILocalChatBackend backend, IEnumerable<ChatProject> saved) =>
        saved.Prepend(backend.LiveAIProject())
            .DistinctBy(p => Path.TrimEndingDirectorySeparator(p.Id), StringComparer.OrdinalIgnoreCase).ToList();

    internal static void EnsureWorkspace(ChatProject project)
    {
        // Only create LiveAI's own folder. Never recreate a missing user project.
        if (string.Equals(project.Id, Folder, StringComparison.OrdinalIgnoreCase))
            Directory.CreateDirectory(Folder);
    }
}
