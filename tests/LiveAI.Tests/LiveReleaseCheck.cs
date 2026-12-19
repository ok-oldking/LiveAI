using LiveAI.Core.Updates;
using Xunit.Abstractions;

namespace LiveAI.Tests;

/// <summary>
/// The update against LiveAI's real GitHub releases. CI never runs this: set <c>LIVEAI_LIVE=1</c>.
/// <code>
/// dotnet test --filter LiveReleaseCheck --environment LIVEAI_LIVE=1 -l "console;verbosity=detailed"
/// </code>
/// <para>
/// The first test needs only the network. The second one is the whole thing end to end and downloads
/// an older release once to have something to update: point <c>LIVEAI_LIVE_FROM</c> at a tag
/// (e.g. <c>v0.1.0</c>) to run it.
/// </para>
/// </summary>
public class LiveReleaseCheck(ITestOutputHelper output)
{
    private static HttpClient NewClient() => new() { Timeout = TimeSpan.FromMinutes(20) };

    [SkippableFact]
    public async Task The_latest_release_can_be_read_a_piece_at_a_time()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_LIVE") != "1");

        using var http = NewClient();
        using var updates = new AppUpdateService(http: http);

        // Pretend to be an ancient install, so the newest release is always an update.
        var update = await updates.CheckAsync("0.0.1");
        Assert.NotNull(update);
        output.WriteLine($"{update!.TagName} from {update.Source}, package {update.Full?.Name} " +
                         $"({update.DownloadSize / 1048576d:F1} MB), range-readable={update.Full?.CanRangeRead}");
        Assert.True(update.Full?.CanRangeRead, "the release has no range-readable full package");
        Assert.True(update.SizeIsUpperBound);

        // What everything else rests on: GitHub answers range requests for a release asset, through
        // the redirect to its storage.
        var package = await HttpRemoteFile.OpenAsync(http, update.Full!.Url);
        output.WriteLine($"ranges work: {package.Length} bytes");
        Assert.Equal(update.Full.Size, package.Length);

        var index = await ZipIndex.ReadAsync(package);
        output.WriteLine($"{index.Entries.Count} entries, last is {index.Entries[^1].Name}");
        Assert.NotNull(index.Find(AppUpdateService.AppExecutableName));
        // The build writes the file list last, so one read at the end of the package gets both.
        Assert.Equal(AppFileManifest.FileName, index.Entries[^1].Name);
    }

    [SkippableFact]
    public async Task An_older_release_updates_to_the_latest_one()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_LIVE") != "1");
        var from = Environment.GetEnvironmentVariable("LIVEAI_LIVE_FROM");
        Skip.If(string.IsNullOrWhiteSpace(from), "Set LIVEAI_LIVE_FROM to the tag to update from.");

        var work = Path.Combine(Path.GetTempPath(), "liveai-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            using var http = NewClient();
            using var updates = new AppUpdateService(http: http, workDirectory: Path.Combine(work, "downloads"));

            // The old version, installed: its package is downloaded whole, which is what a new install does.
            var installed = Path.Combine(work, "installed");
            var older = await DownloadPackageAsync(http, from!, Path.Combine(work, "old.zip"));
            Archives.Extract(older, installed);
            var olderVersion = AppFileManifest.Read(Path.Combine(installed, AppFileManifest.FileName))!.Version;
            output.WriteLine($"installed {olderVersion} from {from}: " +
                             $"{Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories).Count()} files");

            var update = await updates.CheckAsync(olderVersion);
            Assert.NotNull(update);
            output.WriteLine($"updating {olderVersion} -> {update!.Version}");

            var payload = await updates.DownloadAsync(update, installed);
            var fetched = Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).ToList();
            var fetchedBytes = fetched.Sum(file => new FileInfo(file).Length);
            output.WriteLine($"read {fetched.Count} files, {fetchedBytes / 1048576d:F2} MB " +
                             $"out of a {update.Full!.Size / 1048576d:F1} MB package");
            // The point of range-reading: a small part of the package, not all of it.
            Assert.True(fetchedBytes < update.Full.Size / 10, $"fetched {fetchedBytes} bytes");

            AppUpdateService.Apply(payload, installed);

            // Every file of the new version is in place with the hash the release says it should have.
            var manifest = AppFileManifest.Read(Path.Combine(installed, AppFileManifest.FileName))!;
            Assert.Equal(update.Version, manifest.Version);
            foreach (var entry in manifest.Files)
            {
                var path = Path.Combine(installed, entry.Path);
                Assert.True(File.Exists(path), entry.Path);
                Assert.Equal(entry.Sha256, AppFileManifest.Sha256(path));
            }
            output.WriteLine($"all {manifest.Files.Count} files of {manifest.Version} match their hashes");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private async Task<string> DownloadPackageAsync(HttpClient http, string tag, string into)
    {
        var url = $"https://github.com/{AppUpdateService.Repo}/releases/download/{tag}/LiveAI-{tag}-full.zip";
        output.WriteLine($"downloading {url}");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var destination = File.Create(into);
        await source.CopyToAsync(destination);
        return into;
    }
}
