using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiveAI.Core.Updates;

/// <summary>
/// <c>app-files.json</c>: every file of one release with its size and hash. It ships inside each package
/// and sits in the installed folder, which is what lets an update carry only the files that changed:
/// the rest are checked against the installed copy by hash, and files a new version dropped are removed.
/// </summary>
public sealed class AppFileManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("files")] public List<AppFileEntry> Files { get; set; } = [];

    public const string FileName = "app-files.json";

    public static AppFileManifest? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AppFileManifest>(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string Sha256(string path)
    {
        // Share the file: the running app has its own exe and DLLs open.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static async Task<string> Sha256Async(string path, CancellationToken token = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
    }
}

public sealed class AppFileEntry
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
}
