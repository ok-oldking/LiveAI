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

    /// <summary>Identify direct chat links only, independent of query parameters and account routing.</summary>
    public static string? ConversationKey(string providerId, string url)
    {
        if (IdForUrl(url) != providerId) return null;
        var uri = new Uri(url);
        if (!uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        var pattern = providerId == "chatgpt" ? @"^/c/([a-zA-Z0-9_-]+)/?$" : @"^/(?:u/\d+/)?app/([a-zA-Z0-9_-]+)/?$";
        var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, pattern);
        return match.Success ? providerId + "/" + match.Groups[1].Value : null;
    }
}
