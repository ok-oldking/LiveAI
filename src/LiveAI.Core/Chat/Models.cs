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

/// <summary>A project or chat to open; a project lists its own recent chats.</summary>
public sealed record Destination(string Title, string Url, IReadOnlyList<Destination>? Chats = null)
{
    public IReadOnlyList<Destination> ChatList => Chats ?? [];
}

/// <summary>
/// One message of an open conversation, as the chat site shows it. <paramref name="Pictures"/>
/// holds the images sent with a prompt, as data URLs, where they could be read.
/// </summary>
public sealed record ChatMessage(string Role, string Text, string Html = "", int Images = 0, IReadOnlyList<string>? Pictures = null)
{
    public bool IsUser => Role == "user";
}

public sealed record Destinations(IReadOnlyList<Destination> Projects, IReadOnlyList<Destination> Chats)
{
    public static Destinations Empty { get; } = new([], []);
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

/// <summary>A chat tab the user can send to.</summary>
public sealed record ChatTab(string Id, string Title, string Url, string ProviderId)
{
    public override string ToString() => Title;
}
