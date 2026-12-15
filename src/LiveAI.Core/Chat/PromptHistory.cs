using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>Owned by a single chat worker. No message contents or chat titles are written to disk.</summary>
internal sealed class PromptHistory
{
    private readonly string _path;
    private readonly Dictionary<string, Dictionary<string, string>> _sent = new();

    public PromptHistory(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(path));
            if (saved is not null)
                foreach (var (key, prompts) in saved)
                    if (prompts is not null) _sent[key] = prompts;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"Could not load prompt history: {error.Message}");
        }
    }

    // Browsers wrap lines and insert non-breaking spaces. Names and preset IDs can
    // change independently of the instructions actually submitted to the site.
    private static string Fingerprint(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Regex.Replace(text.Trim(), @"\s+", " "))));

    public string[] Names(string key) => _sent.TryGetValue(key, out var prompts)
        ? prompts.Values.Distinct().ToArray() : [];

    public bool Contains(string key, string text) =>
        _sent.TryGetValue(key, out var prompts) && prompts.ContainsKey(Fingerprint(text));

    public static bool Matches(IEnumerable<ChatMessage> messages, string text)
    {
        var hash = Fingerprint(text);
        return messages.Any(m => m.IsUser && Fingerprint(m.Text) == hash);
    }

    public void Remember(string key, string text, string name)
    {
        if (!_sent.TryGetValue(key, out var prompts)) _sent[key] = prompts = new();
        var hash = Fingerprint(text);
        if (prompts.TryGetValue(hash, out var previous) && previous == name) return;
        prompts[hash] = name;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_sent, SettingsStore.JsonOptions));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save prompt history: {error.Message}");
        }
    }

    public IReadOnlyList<ChatMessage> VisibleHistory(string key, IReadOnlyList<ChatMessage> history) =>
        Filter(history, text => Contains(key, text));

    public static IReadOnlyList<ChatMessage> WithoutPrompt(IReadOnlyList<ChatMessage> history, string prompt) =>
        Filter(history, text => Fingerprint(text) == Fingerprint(prompt));

    private static IReadOnlyList<ChatMessage> Filter(IReadOnlyList<ChatMessage> history, Func<string, bool> isPrompt)
    {
        // Keep setup exchanges silent and out of the overlay just as in a fresh chat.
        var visible = new List<ChatMessage>();
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (message.IsUser && isPrompt(message.Text))
            {
                if (i + 1 < history.Count && !history[i + 1].IsUser) i++;
            }
            else visible.Add(message);
        }
        return visible;
    }
}
