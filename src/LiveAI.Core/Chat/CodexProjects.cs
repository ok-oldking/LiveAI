using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

internal static class CodexProjects
{
    internal const string OpenFailed = "Codex could not open the local project.";

    // Thread overrides leave the user's other Codex clients and config.toml alone.
    internal static readonly IReadOnlyDictionary<string, bool> MemoryConfig = new Dictionary<string, bool>
    {
        ["features.memories"] = true,
        ["memories.use_memories"] = true,
        ["memories.generate_memories"] = true
    };

    public static string Instructions(ChatPrompt? prompt)
    {
        if (!LocalProjects.HasInstructions(prompt)) return "";
        var text = prompt.Text.Trim().ReplaceLineEndings("\n");
        // The built-in prompts end with an acknowledgement for providers that send setup as a turn.
        foreach (var ending in new[] { "For now, just say “Ready”.", "现在只需回复“准备好了”。" })
            if (text.EndsWith(ending, StringComparison.Ordinal)) return text[..^ending.Length].TrimEnd();
        return text;
    }

    internal static async Task<string?> EnsureAsync(ICodexAppServer server, ChatProject project, CancellationToken token)
    {
        LocalProjects.EnsureWorkspace(project);
        try
        {
            // The app server reuses the native project for the same key, including after a restart.
            var created = await server.CallAsync("project/create", new
            {
                idempotencyKey = "liveai-local-" + LocalProjects.Fingerprint(project.Id.ToUpperInvariant()),
                name = project.Name,
                roots = new[] { new { path = project.Id } },
                metadata = new { source = "liveai" }
            }, token);
            var projectInfo = created.Prop("project");
            if (projectInfo.Str("id") is not { Length: > 0 } id ||
                !projectInfo.Items("roots").Any(root => string.Equals(root.Str("path"), project.Id, StringComparison.OrdinalIgnoreCase)))
                throw new CodexAppServerException(OpenFailed, refused: true);
            return id;
        }
        catch (CodexAppServerException e) when (e.Refused && (e.Code == -32601 ||
            e.Message.Contains("unknown variant", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase)))
        {
            Log.Info("Codex lacks project/create. Using the local project folder.");
            return null;
        }
    }
}
