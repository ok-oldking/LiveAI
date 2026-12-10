using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using LiveAI.Core.Diagnostics;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.Core.Updates;

/// <summary>
/// One downloadable package of a release. <paramref name="CanRangeRead"/> marks a full package that is
/// worth trying to read the changed files out of with range requests instead of downloading all of it.
/// It is a hope, not a promise: when the server will not range it or it does not turn out to be a zip,
/// the updater downloads the whole package, so being wrong costs two small requests.
/// </summary>
public sealed record UpdatePackage(string Name, string Url, long Size, string? Sha256, bool CanRangeRead = false);

/// <summary>A release newer than the running app.</summary>
public sealed class AppUpdate
{
    public string Version { get; init; } = "";
    public string TagName { get; init; } = "";
    public DateTimeOffset? PublishedAt { get; init; }
    public string? ReleaseUrl { get; init; }
    /// <summary>What changed since the running version, from the changelog or the release body.</summary>
    public string Notes { get; init; } = "";
    /// <summary>Where it was found: "GitHub" or "Mirror酱".</summary>
    public string Source { get; init; } = "";
    /// <summary>
    /// A package holding only the files that changed, built by whoever published it. GitHub releases
    /// carry none — the updater reads the changes out of <see cref="Full"/> instead — but MirrorChyan
    /// builds its own for a given installed version, and that is taken as it comes.
    /// </summary>
    public UpdatePackage? Incremental { get; init; }

    /// <summary>The whole app. Range-readable, so an update usually fetches a small part of it.</summary>
    public UpdatePackage? Full { get; init; }

    public bool CanApply => Incremental is not null || Full is not null;

    /// <summary>
    /// What the download will cost at most. A range-readable full package nearly always costs far less,
    /// but how much less is only known once its index and the installed files have been compared.
    /// </summary>
    public long DownloadSize => (Incremental ?? Full)?.Size ?? 0;

    /// <summary>Whether the size above is an upper bound rather than what the download will cost.</summary>
    public bool SizeIsUpperBound => Incremental is null && Full is { CanRangeRead: true };
}

public sealed record UpdateProgress(string Stage, double Percent, string? Detail = null);

/// <summary>
/// Updates LiveAI in place from its own releases. Each release carries
/// <list type="bullet">
/// <item><c>LiveAI-vX.Y.Z-setup.exe</c>: the installer, for a new install;</item>
/// <item><c>LiveAI-vX.Y.Z-full.zip</c>: the whole app, which an update reads what it needs out of;</item>
/// <item><c>LiveAI-vX.Y.Z-files.json</c>: every file of the release with its hash.</item>
/// </list>
/// There is no separate update package. A zip indexes its contents at the end and compresses each file
/// on its own, so <see cref="RangeUpdate"/> reads the index with a range request, compares the file list
/// in the package with the installed files by hash, and fetches only the ones that differ. Whatever
/// version is installed, the newest release alone is enough, and an update costs what actually changed:
/// a few hundred KB to a couple of MB rather than the whole 140 MB package. The package is downloaded
/// in full only when the server will not range it, when too much changed for it to be worth it, or when
/// a mirror serves its own incremental package instead.
/// <para>
/// Applying works while LiveAI is running, because Windows lets a loaded exe or DLL be renamed: each
/// file is moved aside to <c>*.old</c> and the new one copied in, and any failure undoes every change.
/// The <c>*.old</c> files are listed in <c>update-cleanup.txt</c> and deleted on the next start.
/// Settings, logs and the browser profile live under %APPDATA% and are never touched.
/// </para>
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string Repo = "ok-oldking/LiveAI";
    public const string MirrorResourceId = "LiveAI";
    /// <summary>The full package: one zip per release, which an update reads the changed files out of.</summary>
    public const string FullPattern = "LiveAI-*-full.zip";
    public const string CleanupListName = "update-cleanup.txt";
    public const string AppExecutableName = "LiveAI.exe";

    /// <summary>Never replaced or removed: LiveAI's own update leftovers.</summary>
    private static bool IsProtected(string relativePath)
    {
        var first = Normalize(relativePath).Split('/', 2)[0];
        return string.Equals(first, CleanupListName, StringComparison.OrdinalIgnoreCase)
               || relativePath.EndsWith(".old", StringComparison.OrdinalIgnoreCase);
    }

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly GitHubReleases _gitHub;
    private readonly MirrorChyan? _mirror;
    private readonly string _repo;
    private readonly string _workDirectory;

    public AppUpdateService(
        Func<string?>? mirrorCdk = null,
        HttpClient? http = null,
        string repo = Repo,
        string? workDirectory = null)
    {
        if (http is not null)
        {
            _http = http;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LiveAI", CurrentVersion));
            _ownsHttp = true;
        }

        _gitHub = new GitHubReleases(_http);
        _mirror = mirrorCdk is null ? null : new MirrorChyan(mirrorCdk, _http);
        _repo = repo;
        _workDirectory = workDirectory ?? Path.Combine(AppPaths.ConfigDirectory, "downloads", "app-update");
    }

    /// <summary>The running app's version, e.g. "0.1.0".</summary>
    public static string CurrentVersion { get; } = ReadCurrentVersion();

    private static string ReadCurrentVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = text.IndexOf('+'); // the SDK appends "+<commit>"
        return plus >= 0 ? text[..plus] : text;
    }

    /// <summary>
    /// The latest release when it is newer than <paramref name="currentVersion"/>, else null. The mirror is
    /// asked first when a CDK is set, and GitHub takes over whenever it fails.
    /// </summary>
    public async Task<AppUpdate?> CheckAsync(string? currentVersion = null, CancellationToken token = default)
    {
        currentVersion ??= CurrentVersion;

        if (_mirror is { HasCdk: true })
        {
            try
            {
                var (answered, update) = await CheckMirrorAsync(currentVersion, cdk: null, token).ConfigureAwait(false);
                if (answered) return update;
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // An expired CDK, a used-up quota or a network error: fall back to GitHub.
                Log.Warning($"Mirror酱 could not be reached, using GitHub instead: {error.Message}");
            }
        }

        var release = await _gitHub.FetchLatestAsync(_repo, includePrereleases: false, token).ConfigureAwait(false);
        var latest = Versions.Normalize(release.TagName);
        if (Versions.Compare(latest, currentVersion) <= 0) return null;

        return new AppUpdate
        {
            Version = latest,
            TagName = release.TagName,
            PublishedAt = release.PublishedAt,
            ReleaseUrl = release.HtmlUrl,
            Notes = await FetchNotesAsync(release, currentVersion, latest, token).ConfigureAwait(false),
            Source = "GitHub",
            // A release carries no delta package: the changed files are read out of the full zip.
            Incremental = null,
            Full = ToPackage(GitHubReleases.SelectAsset(release.Assets, FullPattern), canRangeRead: true),
        };
    }

    /// <summary>
    /// Checks a CDK the user just typed by asking the mirror with it. Returns the update it offers, or null
    /// when LiveAI is current; throws with a message to show when the mirror rejects the CDK.
    /// </summary>
    public async Task<AppUpdate?> CheckMirrorCdkAsync(string? cdk, string? currentVersion = null, CancellationToken token = default)
    {
        if (_mirror is null) throw new InvalidOperationException("No mirror source is configured.");
        if (string.IsNullOrWhiteSpace(cdk)) throw new InvalidOperationException(T("No Mirror酱 CDK set. Enter one in Settings."));

        var (answered, update) = await CheckMirrorAsync(currentVersion ?? CurrentVersion, cdk.Trim(), token).ConfigureAwait(false);
        if (!answered) throw new InvalidOperationException(T("Mirror酱 sent no download link. Check that the CDK is valid for LiveAI."));
        return update;
    }

    /// <summary>Answered is false when the mirror knows a newer version but sent no link to it.</summary>
    private async Task<(bool Answered, AppUpdate? Update)> CheckMirrorAsync(string currentVersion, string? cdk, CancellationToken token)
    {
        var currentTag = "v" + Versions.Normalize(currentVersion);
        var mirror = cdk is null
            ? await _mirror!.FetchLatestAsync(MirrorResourceId, currentTag, token).ConfigureAwait(false)
            : await _mirror!.FetchLatestAsync(MirrorResourceId, cdk, currentTag, token).ConfigureAwait(false);

        var latest = Versions.Normalize(mirror.VersionName);
        if (Versions.Compare(latest, currentVersion) <= 0) return (true, null);
        if (string.IsNullOrWhiteSpace(mirror.Url)) return (false, null);

        var tag = string.IsNullOrWhiteSpace(mirror.VersionName) ? "v" + latest : mirror.VersionName;
        // The mirror serves its own delta package when it has built one for the installed version, and
        // the release's full zip until then, which is read a piece at a time like GitHub's. The mirror's
        // download links carry no file name, so what the package is cannot be told from the URL: the
        // delta is the one it says is incremental, and the other is tried as a zip.
        var name = mirror.IsIncremental ? $"LiveAI-{tag}-update.7z" : $"LiveAI-{tag}-full.zip";
        var package = new UpdatePackage(name, mirror.Url!, mirror.FileSize, mirror.Sha256,
            CanRangeRead: !mirror.IsIncremental);

        return (true, new AppUpdate
        {
            Version = latest,
            TagName = tag,
            ReleaseUrl = $"https://github.com/{_repo}/releases/tag/{Uri.EscapeDataString(tag)}",
            Notes = ReleaseBodyNotes(mirror.ReleaseNote),
            Source = "Mirror酱",
            Incremental = mirror.IsIncremental ? package : null,
            Full = mirror.IsIncremental ? null : package,
        });
    }

    private static UpdatePackage? ToPackage(GitHubAsset? asset, bool canRangeRead = false)
    {
        const string prefix = "sha256:";
        if (asset is null) return null;
        var digest = asset.Digest is not null && asset.Digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? asset.Digest[prefix.Length..].Trim().ToLowerInvariant()
            : null;
        return new UpdatePackage(asset.Name, asset.BrowserDownloadUrl, asset.Size, digest, CanRangeRead: canRangeRead);
    }

    /// <summary>The changelog sections newer than the running version, falling back to the release body.</summary>
    private async Task<string> FetchNotesAsync(GitHubRelease release, string current, string latest, CancellationToken token)
    {
        try
        {
            var url = $"https://raw.githubusercontent.com/{_repo}/{Uri.EscapeDataString(release.TagName)}/CHANGELOG.md";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            GitHubReleases.Identify(request);
            using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var notes = ChangelogNotes(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), current, latest);
                if (!string.IsNullOrWhiteSpace(notes)) return notes;
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            // No changelog reachable: the release body says the same thing.
        }

        return ReleaseBodyNotes(release.Body);
    }

    /// <summary>
    /// The <c>## vX.Y.Z</c> sections of a changelog that are newer than <paramref name="current"/> and not
    /// newer than <paramref name="latest"/>, newest first: what this update brings, skipped releases included.
    /// </summary>
    public static string ChangelogNotes(string changelog, string current, string latest)
    {
        var result = new StringBuilder();
        var keep = false;
        foreach (var raw in changelog.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                var token = line[3..].Trim().Split(' ', 2)[0].Trim('[', ']');
                var version = Versions.Normalize(token);
                keep = Versions.TryParse(version, out _, out _)
                       && Versions.Compare(version, current) > 0
                       && Versions.Compare(version, latest) <= 0;
                if (keep)
                {
                    if (result.Length > 0) result.AppendLine();
                    result.AppendLine(line);
                }
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                keep = false; // the changelog's own title
                continue;
            }

            if (keep) result.AppendLine(line);
        }

        return result.ToString().Trim();
    }

    /// <summary>A release body without its downloads table: the part that says what changed.</summary>
    public static string ReleaseBodyNotes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("## ", StringComparison.Ordinal) || l.StartsWith("### ", StringComparison.Ordinal));
        if (start < 0) return body.Trim();
        var downloads = Array.FindIndex(lines, l => l.Contains("Download", StringComparison.OrdinalIgnoreCase) && l.StartsWith('#'));
        var end = downloads > start ? downloads : lines.Length;
        return string.Join('\n', lines[start..end]).Trim();
    }

    /// <summary>
    /// Fetches what is needed to bring <paramref name="targetDirectory"/> up to date and returns the folder
    /// to hand to <see cref="Apply"/>. Normally that means reading the files that changed out of the
    /// release's full package with range requests, without downloading the rest of it.
    /// </summary>
    public async Task<string> DownloadAsync(
        AppUpdate update,
        string targetDirectory,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken token = default)
    {
        if (!update.CanApply)
            throw new InvalidOperationException(T("This release has no package LiveAI can apply; download the installer instead."));

        if (Directory.Exists(_workDirectory)) Directory.Delete(_workDirectory, recursive: true);
        Directory.CreateDirectory(_workDirectory);

        var full = update.Full;
        if (full is { CanRangeRead: true })
        {
            var ranged = await TryRangeUpdateAsync(full, targetDirectory, progress, token).ConfigureAwait(false);
            if (ranged is not null) return ranged;
        }

        if (update.Incremental is { } incremental)
        {
            var payload = await FetchAsync(incremental, "update", progress, token).ConfigureAwait(false);
            progress?.Report(new UpdateProgress(T("Checking"), 94, T("Comparing with the installed files…")));
            var missing = await Task.Run(() => MissingFiles(payload, targetDirectory), token).ConfigureAwait(false);
            if (missing.Count == 0) return payload;

            Log.Info($"The update package is missing {missing.Count} files (e.g. {missing[0]}); taking the full package.");
            full ??= await ResolveFullPackageAsync(update.TagName, token).ConfigureAwait(false);
            if (full is null)
            {
                throw new InvalidOperationException(T(
                    "The update package is missing {0} files (such as {1}) and this release has no full package; download the installer instead.",
                    missing.Count, missing[0]));
            }
            Directory.Delete(payload, recursive: true);
        }

        var whole = await FetchAsync(full!, "full", progress, token).ConfigureAwait(false);
        var stillMissing = MissingFiles(whole, targetDirectory);
        if (stillMissing.Count > 0)
            throw new InvalidOperationException(T("The full package is incomplete: {0} is missing.", stillMissing[0]));
        return whole;
    }

    /// <summary>
    /// Reads the changed files out of the full package with range requests. Returns null when that cannot
    /// be done — a server that ignores ranges, a package laid out some other way, or so much changed that
    /// the whole download is no worse — and the caller falls back to downloading it.
    /// </summary>
    private async Task<string?> TryRangeUpdateAsync(
        UpdatePackage package, string targetDirectory, IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        var payload = Path.Combine(_workDirectory, "ranged");
        try
        {
            var remote = await HttpRemoteFile.OpenAsync(_http, package.Url, token).ConfigureAwait(false);
            var result = await RangeUpdate.PrepareAsync(remote, targetDirectory, payload, progress, token).ConfigureAwait(false);
            Log.Info($"Fetched {result.ChangedFiles} of {result.TotalFiles} files " +
                     $"({result.FetchedBytes / 1048576d:F1} MB in {result.Requests} requests) from {package.Name}");
            return payload;
        }
        catch (RangeUpdateException error)
        {
            Log.Info($"Reading {package.Name} piece by piece did not work out ({error.Message}); downloading all of it.");
            TryDelete(payload);
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException && !token.IsCancellationRequested)
        {
            // A dropped connection mid-way: the whole download retries from scratch and resumes nothing,
            // which is still better than failing the update.
            Log.Warning($"Reading {package.Name} piece by piece failed ({error.Message}); downloading all of it.");
            TryDelete(payload);
            return null;
        }
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The release's full package on GitHub, for a mirror update whose own package fell short.</summary>
    private async Task<UpdatePackage?> ResolveFullPackageAsync(string tagName, CancellationToken token)
    {
        try
        {
            var release = await _gitHub.FetchLatestAsync(_repo, includePrereleases: false, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(tagName) && Versions.Compare(release.TagName, tagName) != 0) return null;
            return ToPackage(GitHubReleases.SelectAsset(release.Assets, FullPattern), canRangeRead: true);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Log.Warning($"No full package found for {tagName}: {error.Message}");
            return null;
        }
    }

    private async Task<string> FetchAsync(UpdatePackage package, string folder, IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        var archive = Path.Combine(_workDirectory, Path.GetFileName(package.Name));
        using var request = new HttpRequestMessage(HttpMethod.Get, package.Url);
        GitHubReleases.Identify(request);
        using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? package.Size;
            await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var destination = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);

            var buffer = new byte[1 << 16];
            long received = 0;
            var reported = DateTime.MinValue;
            int read;
            while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                received += read;
                if (DateTime.UtcNow - reported > TimeSpan.FromMilliseconds(150))
                {
                    reported = DateTime.UtcNow;
                    progress?.Report(new UpdateProgress(T("Downloading"), total > 0 ? received * 80.0 / total : 0,
                        $"{received / 1024.0 / 1024.0:0.0} / {(total > 0 ? total / 1024.0 / 1024.0 : 0):0.0} MB"));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(package.Sha256))
        {
            progress?.Report(new UpdateProgress(T("Checking"), 82, T("Checking SHA-256…")));
            var actual = await AppFileManifest.Sha256Async(archive, token).ConfigureAwait(false);
            if (!string.Equals(actual, package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(archive);
                throw new InvalidOperationException(T("{0} failed its SHA-256 check; the download was damaged.", package.Name));
            }
        }

        progress?.Report(new UpdateProgress(T("Unpacking"), 86, package.Name));
        var payload = Path.Combine(_workDirectory, folder);
        await Task.Run(() => Archives.Extract(archive, payload, token), token).ConfigureAwait(false);
        File.Delete(archive);
        return payload;
    }

    /// <summary>
    /// Files the new version needs that are neither in <paramref name="payloadDirectory"/> nor already installed
    /// in <paramref name="targetDirectory"/> with the same hash. Empty means the payload is enough to update.
    /// </summary>
    public static List<string> MissingFiles(string payloadDirectory, string targetDirectory)
    {
        var manifest = AppFileManifest.Read(Path.Combine(payloadDirectory, AppFileManifest.FileName));
        // Without the file list there is no way to tell what the new version consists of.
        if (manifest is null || manifest.Files.Count == 0) return [AppFileManifest.FileName];
        if (!manifest.Files.Any(f => string.Equals(f.Path, AppExecutableName, StringComparison.OrdinalIgnoreCase)))
            return [AppExecutableName];

        var missing = new List<string>();
        foreach (var entry in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(entry.Path) || !IsSafe(entry.Path) || IsProtected(entry.Path)) continue;
            if (File.Exists(Path.Combine(payloadDirectory, entry.Path))) continue;

            var installed = Path.Combine(targetDirectory, entry.Path);
            if (!File.Exists(installed) || string.IsNullOrWhiteSpace(entry.Sha256)
                || !string.Equals(AppFileManifest.Sha256(installed), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                missing.Add(entry.Path);
            }
        }

        return missing;
    }

    /// <summary>
    /// Puts the files in <paramref name="payloadDirectory"/> into <paramref name="targetDirectory"/>, and removes
    /// the files the installed version had that the new one does not. All or nothing: a failure undoes everything.
    /// </summary>
    public static void Apply(string payloadDirectory, string targetDirectory)
    {
        payloadDirectory = Path.GetFullPath(payloadDirectory);
        targetDirectory = Path.GetFullPath(targetDirectory);

        var incoming = Directory.EnumerateFiles(payloadDirectory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(payloadDirectory, file))
            .Where(relative => !IsProtected(relative))
            .ToList();

        // What the new version consists of: its file list when the payload carries one (an incremental
        // package holds only the changed files, the rest are installed already), else what is in the payload.
        var newVersion = AppFileManifest.Read(Path.Combine(payloadDirectory, AppFileManifest.FileName))?.Files
            .Select(f => f.Path).Append(AppFileManifest.FileName).Concat(incoming) ?? incoming;
        var kept = new HashSet<string>(newVersion.Select(Normalize), StringComparer.OrdinalIgnoreCase);

        var dropped = (AppFileManifest.Read(Path.Combine(targetDirectory, AppFileManifest.FileName))?.Files ?? [])
            .Select(f => f.Path)
            .Where(relative => !string.IsNullOrWhiteSpace(relative) && IsSafe(relative) && !IsProtected(relative))
            .Where(relative => !kept.Contains(Normalize(relative)))
            .Where(relative => File.Exists(Path.Combine(targetDirectory, relative)))
            .ToList();

        // (destination, where the previous file went) — null when nothing was there before.
        var changes = new List<(string Destination, string? Backup)>();
        try
        {
            foreach (var relative in incoming)
            {
                var destination = Path.Combine(targetDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var backup = File.Exists(destination) ? MoveAside(destination) : null;
                changes.Add((destination, backup));
                File.Copy(Path.Combine(payloadDirectory, relative), destination, overwrite: false);
            }

            foreach (var relative in dropped)
            {
                var destination = Path.Combine(targetDirectory, relative);
                changes.Add((destination, MoveAside(destination)));
            }
        }
        catch
        {
            Rollback(changes);
            throw;
        }

        var backups = changes.Where(c => c.Backup is not null).Select(c => c.Backup!).ToList();
        if (backups.Count == 0) return;
        try
        {
            File.AppendAllLines(Path.Combine(targetDirectory, CleanupListName), backups, new UTF8Encoding(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The update itself went through; leftover *.old files do no harm.
            Log.Warning($"Could not record the update's leftover files: {error.Message}");
        }
    }

    /// <summary>Deletes the <c>*.old</c> files a previous update left. Call at startup, before anything loads.</summary>
    public static void CleanupAfterUpdate(string targetDirectory)
    {
        var list = Path.Combine(targetDirectory, CleanupListName);
        if (File.Exists(list))
        {
            var remaining = new List<string>();
            foreach (var path in File.ReadAllLines(list).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    remaining.Add(path); // still open somewhere; try again next start
                }
            }

            try
            {
                if (remaining.Count == 0) File.Delete(list);
                else File.WriteAllLines(list, remaining, new UTF8Encoding(false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"Could not update {CleanupListName}: {error.Message}");
            }
        }

        try
        {
            var work = Path.Combine(AppPaths.ConfigDirectory, "downloads", "app-update");
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not clear the update folder: {error.Message}");
        }
    }

    private static string MoveAside(string path)
    {
        var backup = path + ".old";
        for (var attempt = 1; File.Exists(backup); attempt++)
        {
            try
            {
                File.SetAttributes(backup, FileAttributes.Normal);
                File.Delete(backup);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                backup = $"{path}.{attempt}.old"; // an older backup is still open
            }
        }

        File.Move(path, backup);
        return backup;
    }

    private static void Rollback(List<(string Destination, string? Backup)> changes)
    {
        for (var i = changes.Count - 1; i >= 0; i--)
        {
            var (destination, backup) = changes[i];
            try
            {
                if (File.Exists(destination) && (backup is null || File.Exists(backup))) File.Delete(destination);
                if (backup is not null && File.Exists(backup)) File.Move(backup, destination);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"Could not undo the change to {destination}: {error.Message}");
            }
        }
    }

    /// <summary>Rejects an absolute path or one that walks out of the folder.</summary>
    private static bool IsSafe(string relativePath) =>
        !Path.IsPathRooted(relativePath) && !Normalize(relativePath).Split('/').Any(part => part is ".." or "." or "");

    private static string Normalize(string relativePath) => relativePath.Replace('\\', '/');

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
