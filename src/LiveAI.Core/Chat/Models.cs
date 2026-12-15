namespace LiveAI.Core.Chat;

[Flags]
public enum Capability
{
    None = 0,
    ImageUpload = 1,
    Dictation = 2,
    ReadAloud = 4,
    /// <summary>The site works in a headless browser.</summary>
    Headless = 8,
}

public sealed class UsageLimitException(string message) : Exception(message);

public sealed record ThinkingOption(string Id, string Label, string Description = "");

public sealed record ModelOption(
    string Id, string Label, string Description = "", string Badge = "",
    IReadOnlyList<ThinkingOption>? ThinkingLevels = null)
{
    public IReadOnlyList<ThinkingOption> Levels => ThinkingLevels ?? [];
}

public sealed record ModelPickerState(
    IReadOnlyList<ModelOption> Models,
    string SelectedModelId = "",
    string SelectedThinkingId = "",
    string SelectedThinkingLabel = "",
    string ThinkingHeader = "Thinking")
{
    public static ModelPickerState Empty { get; } = new([]);
    public ModelOption? Selected => Models.FirstOrDefault(m => m.Id == SelectedModelId);
}

/// <summary>One message in this session, with any screenshots as data URLs.</summary>
public sealed record ChatMessage(string Role, string Text, string Html = "", IReadOnlyList<string>? Pictures = null)
{
    public bool IsUser => Role == "user";
}

public sealed record ReplyLink(string Label, string Url);

/// <summary>What the latest reply looks like right now.</summary>
public sealed record ResponseSnapshot(
    bool HasNewTurn,
    bool IsGenerating,
    bool HasCompletionControls,
    string Text,
    string Status,
    IReadOnlyList<ReplyLink>? Links = null,
    string Html = "",
    /// <summary>Text to read aloud: the reply without code blocks.</summary>
    string? Speech = null,
    string? ErrorMessage = null)
{
    public string SpokenText => Speech ?? Text;
    public IReadOnlyList<ReplyLink> LinkList => Links ?? [];
}

/// <summary>Project identities are scoped to a provider. Labels can be shared by multiple projects.</summary>
public sealed record ChatProject(string Id, string Name, string Source)
{
    public bool Matches(string search) => Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)
        || Source.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A fresh session identifier prevents queued work reaching a different conversation.</summary>
public sealed record ChatSession(string Id, string ProviderId, IReadOnlyList<ChatMessage>? History = null, string? Label = null,
    string? Title = null, ChatProject? Project = null);

/// <summary>The target is a site URL or a transient desktop accessibility identifier.</summary>
public sealed record RecentChat(string Title, string Target, IReadOnlyList<string> PromptNames,
    bool IsCurrent, string? Project = null, bool StartsChat = false, ChatProject? Scope = null);
