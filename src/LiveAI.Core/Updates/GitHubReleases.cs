using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LiveAI.Core.Updates;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; set; } = [];
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    /// <summary>"sha256:&lt;hex&gt;", for assets GitHub has recorded a digest for.</summary>
    [JsonPropertyName("digest")] public string? Digest { get; set; }
}

/// <summary>Reads the latest release of a GitHub repository, with a short cache.</summary>
public sealed class GitHubReleases(HttpClient http)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, (GitHubRelease Release, DateTimeOffset At)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<GitHubRelease> FetchLatestAsync(string repo, bool includePrereleases = false, CancellationToken token = default)
    {
        var key = $"{repo}|{includePrereleases}";
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < CacheTtl)
                return cached.Release;
        }

        var release = await FetchAsync(repo, includePrereleases, token).ConfigureAwait(false);
        lock (_cache) _cache[key] = (release, DateTimeOffset.UtcNow);
        return release;
    }

    private async Task<GitHubRelease> FetchAsync(string repo, bool includePrereleases, CancellationToken token)
    {
        if (!includePrereleases)
        {
            using var latest = await GetAsync($"https://api.github.com/repos/{repo}/releases/latest", token).ConfigureAwait(false);
            if (latest.IsSuccessStatusCode)
            {
                await using var stream = await latest.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, cancellationToken: token).ConfigureAwait(false);
                if (release is not null) return release;
            }
            else if (latest.StatusCode != HttpStatusCode.NotFound)
            {
                throw await DescribeAsync(latest, repo, token).ConfigureAwait(false);
            }
        }

        // No "latest" release yet (every release is a prerelease), or prereleases were asked for.
        using var list = await GetAsync($"https://api.github.com/repos/{repo}/releases?per_page=10", token).ConfigureAwait(false);
        if (!list.IsSuccessStatusCode) throw await DescribeAsync(list, repo, token).ConfigureAwait(false);

        await using var listStream = await list.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(listStream, cancellationToken: token).ConfigureAwait(false) ?? [];
        var match = releases.FirstOrDefault(r => !r.Draft && (includePrereleases || !r.Prerelease));
        return match ?? throw new HttpRequestException($"{repo} has no published release.");
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        Identify(request);
        // Awaited rather than returned: the request is disposed when this method returns.
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Names us to GitHub, whose API answers 403 to a request without a User-Agent. It goes on the
    /// request and not on the client, so that passing in a client the rest of the app shares works too.
    /// </summary>
    public static void Identify(HttpRequestMessage request)
    {
        if (request.Headers.UserAgent.Count == 0)
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LiveAI", AppUpdateService.CurrentVersion));
    }

    private static async Task<HttpRequestException> DescribeAsync(HttpResponseMessage response, string repo, CancellationToken token)
    {
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        // The anonymous API allows 60 requests an hour per address, which a shared address can exhaust.
        var rateLimited = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                          && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
                          && remaining.FirstOrDefault() == "0";
        var detail = rateLimited ? "GitHub's rate limit for this address is used up; try again later."
            : body.Length > 200 ? body[..200] : body;
        return new HttpRequestException($"GitHub returned {(int)response.StatusCode} for {repo}: {detail}");
    }

    /// <summary>The first asset matching one of the "|"-separated wildcard patterns, in the order given.</summary>
    public static GitHubAsset? SelectAsset(IReadOnlyList<GitHubAsset> assets, string patterns)
    {
        foreach (var pattern in (patterns.Length == 0 ? "*" : patterns).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var regex = Wildcard(pattern);
            var match = assets.FirstOrDefault(a => regex.IsMatch(a.Name));
            if (match is not null) return match;
        }
        return null;
    }

    private static Regex Wildcard(string pattern) =>
        new($"^{Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".")}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
