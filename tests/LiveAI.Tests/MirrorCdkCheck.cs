using System.Net.Http.Headers;
using LiveAI.Core.Updates;
using Xunit.Abstractions;

namespace LiveAI.Tests;

/// <summary>
/// Live Mirror酱 checks require an explicit opt-in and a CDK. Each CDK query uses daily quota.
/// <code>
/// dotnet test --filter MirrorCdkCheck --environment LIVEAI_LIVE_MIRROR=1 -l "console;verbosity=detailed"
/// </code>
/// The upgrade test also needs LIVEAI_LIVE=1 and LIVEAI_LIVE_FROM for the older GitHub release.
/// </summary>
public class MirrorCdkCheck(ITestOutputHelper output)
{
    private const string CdkFileName = "mirror-cdk.local.txt";

    [SkippableFact]
    public async Task Ask_the_real_mirror_about_LiveAI()
    {
        var cdk = FindCdk();
        Skip.If(cdk is null, $"No CDK: put one in {CdkFileName} or LIVEAI_MIRROR_CDK.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LiveAI", "0.1.0"));
        var mirror = new MirrorChyan(() => cdk, http);

        MirrorRelease release;
        try
        {
            // The installed version we claim to be: the mirror answers with a delta when it holds the
            // pair. LIVEAI_MIRROR_FROM asks as a version that is actually on the mirror.
            var from = Environment.GetEnvironmentVariable("LIVEAI_MIRROR_FROM") ?? "v0.0.1";
            output.WriteLine($"asking as {from}");
            release = await mirror.FetchLatestAsync(AppUpdateService.MirrorResourceId, from);
        }
        catch (InvalidOperationException error)
        {
            // The mirror answered and said no. What matters is that the answer reached the user as a
            // sentence they can act on, not as a bare error code.
            output.WriteLine($"Mirror酱 refused: {error.Message}");
            Assert.DoesNotContain("returned error", error.Message);
            Assert.NotEqual("", error.Message.Trim());
            return;
        }

        output.WriteLine($"version={release.VersionName} channel={release.Channel} " +
                         $"incremental={release.IsIncremental} size={release.FileSize} url={(release.Url is null ? "none" : "yes")}");
        Assert.NotEqual("", release.Version);

        if (release.Url is null)
        {
            output.WriteLine("No download link: the CDK does not cover this resource, or there is no release yet.");
            return;
        }

        // A link did come back, so check the thing the range update depends on: that whatever serves it
        // answers range requests. This is the one part no local test can stand in for.
        if (release.IsIncremental)
        {
            output.WriteLine("The mirror sent an incremental package, which is downloaded whole.");
            return;
        }

        var file = await HttpRemoteFile.OpenAsync(http, release.Url);
        output.WriteLine($"Ranges work: {file.Length} bytes, read the first 4 as " +
                         $"{Convert.ToHexString(await file.ReadAsync(0, 4))}");
        Assert.True(file.Length > 0);

        var index = await ZipIndex.ReadAsync(file);
        output.WriteLine($"{index.Entries.Count} entries, last is {index.Entries[^1].Name}");
        Assert.NotNull(index.Find(AppFileManifest.FileName));
    }

    [SkippableFact]
    public async Task An_older_release_updates_through_the_mirror()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_LIVE") != "1",
            "Downloading the older release from GitHub requires LIVEAI_LIVE=1.");
        var cdk = FindCdk();
        Skip.If(cdk is null, $"No CDK: put one in {CdkFileName} or LIVEAI_MIRROR_CDK.");
        var from = Environment.GetEnvironmentVariable("LIVEAI_LIVE_FROM");
        Skip.If(string.IsNullOrWhiteSpace(from), "Set LIVEAI_LIVE_FROM to the tag to update from.");

        var work = Path.Combine(Path.GetTempPath(), "liveai-mirror-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            // A CDK is set, so the service asks Mirror酱 first and only falls back to GitHub.
            using var updates = new AppUpdateService(() => cdk, http, Path.Combine(work, "downloads"));

            var installed = Path.Combine(work, "installed");
            var url = $"https://github.com/{AppUpdateService.Repo}/releases/download/{from}/LiveAI-{from}-full.zip";
            var older = Path.Combine(work, "old.zip");
            await using (var source = await http.GetStreamAsync(url))
            await using (var destination = File.Create(older))
                await source.CopyToAsync(destination);
            Archives.Extract(older, installed);
            var olderVersion = AppFileManifest.Read(Path.Combine(installed, AppFileManifest.FileName))!.Version;

            var update = await updates.CheckAsync(olderVersion);
            Assert.NotNull(update);
            Assert.Equal("Mirror酱", update!.Source);
            output.WriteLine($"{olderVersion} -> {update.Version} from {update.Source}, " +
                             $"incremental={update.Incremental is not null}");

            var payload = await updates.DownloadAsync(update, installed);
            var payloadBytes = Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
            // Two different costs: a delta is downloaded whole, so the package size is what it costs,
            // while a full package is read in pieces and the files written are roughly what came over.
            output.WriteLine(update.Incremental is not null
                ? $"downloaded a {update.DownloadSize / 1048576d:F2} MB delta, {payloadBytes / 1048576d:F2} MB of files"
                : $"read {payloadBytes / 1048576d:F2} MB out of a {update.DownloadSize / 1048576d:F1} MB package");
            if (update.Incremental is null)
                Assert.True(payloadBytes < update.DownloadSize / 10, $"read {payloadBytes} bytes");

            AppUpdateService.Apply(payload, installed);

            var manifest = AppFileManifest.Read(Path.Combine(installed, AppFileManifest.FileName))!;
            Assert.Equal(update.Version, manifest.Version);
            foreach (var entry in manifest.Files)
                Assert.Equal(entry.Sha256, AppFileManifest.Sha256(Path.Combine(installed, entry.Path)));
            output.WriteLine($"all {manifest.Files.Count} files of {manifest.Version} match their hashes");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The first key in the local file, or the environment variable.</summary>
    private static string? FindCdk()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_LIVE_MIRROR") != "1",
            "Live MirrorChyan checks use CDK quota and require LIVEAI_LIVE_MIRROR=1.");
        var fromEnvironment = Environment.GetEnvironmentVariable("LIVEAI_MIRROR_CDK")?.Trim();
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, CdkFileName);
            if (!File.Exists(path)) continue;
            return File.ReadLines(path)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0 && !line.StartsWith('#'));
        }

        return null;
    }
}
