using System.Text.Json;
using System.Text.Json.Serialization;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.Core.Updates;

/// <summary>What MirrorChyan knows about the latest version of a resource.</summary>
public sealed class MirrorRelease
{
    /// <summary>The release tag as published, e.g. "v1.2.3".</summary>
    public string VersionName { get; init; } = "";
    public string Version { get; init; } = "";
    /// <summary>Download link; only present with a valid CDK.</summary>
    public string? Url { get; init; }
    public string? Sha256 { get; init; }
    public string? Channel { get; init; }
    public long FileSize { get; init; }
    public string? ReleaseNote { get; init; }
    /// <summary>The link is a package of the files changed since the current version, not the whole app.</summary>
    public bool IsIncremental { get; init; }
}

/// <summary>
/// The mirror source: MirrorChyan (https://mirrorchyan.com) serves the same release packages from
/// servers inside China, where the GitHub download often stalls. A paid CDK is needed for a link,
/// and asking for a <c>current_version</c> gets an incremental package when the mirror has one.
/// </summary>
public sealed class MirrorChyan(Func<string?> cdk, HttpClient http)
{
    public const string ApiBase = "https://mirrorchyan.com/api/resources";
    public const string UserAgent = "LiveAI";

    public bool HasCdk => !string.IsNullOrWhiteSpace(cdk()?.Trim());

    public Task<MirrorRelease> FetchLatestAsync(string resourceId, string? currentVersion, CancellationToken token = default) =>
        FetchLatestAsync(resourceId, cdk()?.Trim(), currentVersion, token);

    public async Task<MirrorRelease> FetchLatestAsync(string resourceId, string? key, string? currentVersion, CancellationToken token = default)
    {
        key = key?.Trim();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException(T("No Mirror酱 CDK set. Enter one in Settings."));

        using var response = await http.GetAsync(BuildUrl(resourceId, key, currentVersion), token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);

        ResponseDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ResponseDto>(body);
        }
        catch (JsonException)
        {
            throw new HttpRequestException(T("Mirror酱 sent a reply LiveAI could not read (HTTP {0}).", (int)response.StatusCode));
        }

        if (dto is null) throw new HttpRequestException(T("Mirror酱 sent an empty reply (HTTP {0}).", (int)response.StatusCode));
        if (dto.Code != 0) throw new InvalidOperationException(Describe(dto.Code, dto.Msg));
        var data = dto.Data ?? throw new InvalidOperationException(T("Mirror酱's reply had no data."));

        return new MirrorRelease
        {
            VersionName = data.VersionName,
            Version = Versions.Normalize(data.VersionName),
            Url = string.IsNullOrWhiteSpace(data.Url) ? null : data.Url,
            Sha256 = string.IsNullOrWhiteSpace(data.Sha256) ? null : data.Sha256.Trim().ToLowerInvariant(),
            Channel = data.Channel,
            FileSize = data.FileSize ?? 0,
            ReleaseNote = data.ReleaseNote,
            IsIncremental = string.Equals(data.UpdateType, "incremental", StringComparison.OrdinalIgnoreCase),
        };
    }

    public static string BuildUrl(string resourceId, string cdk, string? currentVersion)
    {
        var query = new List<string>
        {
            "cdk=" + Uri.EscapeDataString(cdk),
            "user_agent=" + Uri.EscapeDataString(UserAgent),
            "channel=stable",
            "os=win",
        };
        // With the current version the mirror can answer with only what changed since it.
        if (!string.IsNullOrWhiteSpace(currentVersion))
            query.Add("current_version=" + Uri.EscapeDataString(currentVersion.Trim()));

        return $"{ApiBase}/{Uri.EscapeDataString(resourceId.Trim())}/latest?{string.Join('&', query)}";
    }

    /// <summary>MirrorChyan's error codes, as something the user can act on.</summary>
    public static string Describe(int code, string? message) => code switch
    {
        1001 => T("Mirror酱 rejected the request: {0}", message ?? ""),
        7001 => T("This Mirror酱 CDK has expired. Renew it or enter another one."),
        7002 => T("This Mirror酱 CDK is not valid. Check that you copied all of it."),
        7003 => T("This Mirror酱 CDK has no downloads left today. Try again tomorrow."),
        7004 => T("This Mirror酱 CDK is for another kind of resource."),
        7005 => T("This Mirror酱 CDK has been blocked."),
        8001 => T("Mirror酱 does not have this resource."),
        _ => T("Mirror酱 returned error {0}: {1}", code, message ?? ""),
    };

    private sealed class ResponseDto
    {
        [JsonPropertyName("code")] public int Code { get; set; }
        [JsonPropertyName("msg")] public string? Msg { get; set; }
        [JsonPropertyName("data")] public DataDto? Data { get; set; }
    }

    private sealed class DataDto
    {
        [JsonPropertyName("version_name")] public string VersionName { get; set; } = "";
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("channel")] public string? Channel { get; set; }
        [JsonPropertyName("filesize")] public long? FileSize { get; set; }
        [JsonPropertyName("release_note")] public string? ReleaseNote { get; set; }
        [JsonPropertyName("update_type")] public string? UpdateType { get; set; }
    }
}
