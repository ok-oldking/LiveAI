namespace LiveAI.Core.Chat;

public static class ChatProviders
{
    public const string DefaultId = "chatgpt";

    /// <summary>Create one instance of each site; instances keep small per-site caches.</summary>
    public static IReadOnlyDictionary<string, IChatProvider> CreateAll() =>
        new Dictionary<string, IChatProvider>
        {
            ["chatgpt"] = new ChatGptProvider(),
            ["gemini"] = new GeminiProvider(),
        };

    public static readonly IReadOnlyList<(string Id, string Name, string Home)> Sites =
    [
        ("chatgpt", "ChatGPT", "https://chatgpt.com/"),
        ("gemini", "Gemini", "https://gemini.google.com/app"),
    ];

    public static string? IdForUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return null;
        return uri.Host switch
        {
            "chatgpt.com" or "www.chatgpt.com" => "chatgpt",
            "gemini.google.com" => "gemini",
            _ => null,
        };
    }

    public static bool IsSupported(string url) => IdForUrl(url) is not null;
}
