using System.Net.Sockets;
using System.Text.Json;

namespace LiveAI.Core.Chat;

public sealed record BrowserProfile(string Directory, string Name);

/// <summary>Finds remote-debugging endpoints and Chromium profiles; plain file reads, any OS.</summary>
public static class BrowserDiscovery
{
    /// <summary>The live endpoint written to DevToolsActivePort by a browser with remote debugging on.</summary>
    public static string? FindCdpEndpoint(IEnumerable<string> userDataDirectories)
    {
        foreach (var directory in userDataDirectories)
        {
            var endpoint = EndpointFromActivePort(Path.Combine(directory, "DevToolsActivePort"));
            if (endpoint is not null) return endpoint;
        }
        return null;
    }

    public static string? EndpointFromActivePort(string file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        if (lines.Length == 0 || !int.TryParse(lines[0].Trim(), out var port) || port is <= 0 or >= 65536 || !PortIsOpen(port))
            return null;
        var path = lines.Length > 1 ? lines[1].Trim() : "";
        return path.StartsWith("/devtools/browser/") ? $"ws://127.0.0.1:{port}{path}" : $"http://127.0.0.1:{port}";
    }

    private static bool PortIsOpen(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(300) && client.Connected;
        }
        catch (Exception error) when (error is SocketException or AggregateException) { return false; }
    }

    /// <summary>Profiles inside a Chromium user data folder, in the browser's own order.</summary>
    public static IReadOnlyList<BrowserProfile> ListProfiles(string userDataDirectory)
    {
        var localState = Path.Combine(userDataDirectory, "Local State");
        var profiles = new List<BrowserProfile>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(localState));
            var section = document.RootElement.Prop("profile");
            var cache = section.Prop("info_cache");
            if (cache.ValueKind != JsonValueKind.Object) return profiles;
            var order = section.Items("profiles_order").Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            var keys = order.Where(k => cache.TryGetProperty(k, out _)).ToList();
            keys.AddRange(cache.EnumerateObject().Select(p => p.Name).Where(k => !keys.Contains(k))
                .OrderBy(k => k == "Default" ? 0 : 1).ThenBy(k => k, StringComparer.OrdinalIgnoreCase));
            foreach (var key in keys)
            {
                var info = cache.GetProperty(key);
                var name = info.Str("name");
                var user = info.Str("user_name");
                profiles.Add(new BrowserProfile(key, user.Length > 0 ? $"{name} ({user})" : name.Length > 0 ? name : key));
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return profiles;
    }
}
