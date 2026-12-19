using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LiveAI.Core.Updates;

namespace LiveAI.Tests;

/// <summary>
/// Reading an update out of a full package without downloading it. The packages here are built the way
/// tools/build-release.ps1 builds the real one: every entry compressed on its own, app-files.json last.
/// </summary>
public class RangeUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "liveai-range-" + Guid.NewGuid().ToString("N")[..8]);

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A package of the given files, plus the app-files.json describing them, written last.</summary>
    private string BuildPackage(string name, Dictionary<string, string> files, string version = "1.1.0", bool manifestLast = true)
    {
        var path = Path.Combine(Dir("packages"), name);
        var manifest = new AppFileManifest
        {
            Version = version,
            Files = files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new AppFileEntry
            {
                Path = f.Key,
                Size = Encoding.UTF8.GetByteCount(f.Value),
                Sha256 = Sha256OfText(f.Value),
            }).ToList(),
        };

        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        if (!manifestLast) WriteEntry(zip, AppFileManifest.FileName, JsonSerializer.Serialize(manifest));
        foreach (var (entryName, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            WriteEntry(zip, entryName, content);
        if (manifestLast) WriteEntry(zip, AppFileManifest.FileName, JsonSerializer.Serialize(manifest));
        return path;
    }

    private sealed class MirrorServer(string updateType, byte[] package) : HttpMessageHandler
    {
        public int Downloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string link = "https://mirrorchyan.com/api/resources/download/test";
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath == "/api/resources/LiveAI/latest")
            {
                var data = new { version_name = "v1.1.0", url = link, update_type = updateType, filesize = package.Length };
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }))
                });
            }

            Assert.Equal(link, request.RequestUri.AbsoluteUri);
            Downloads++;
            Assert.Null(request.Headers.Range);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(package) });
        }
    }

    [Theory]
    [InlineData("full")]
    [InlineData("incremental")]
    public async Task MirrorChyan_downloads_the_package_once_without_probes_or_ranges(string updateType)
    {
        var package = BuildPackage("mirror.zip", new() { ["LiveAI.exe"] = "new" });
        var server = new MirrorServer(updateType, File.ReadAllBytes(package));
        using var http = new HttpClient(server);
        using var updater = new AppUpdateService(() => "test-cdk", http, workDirectory: Dir("work"));
        var update = await updater.CheckAsync("1.0.0");
        Assert.NotNull(update);
        Assert.Equal(0, server.Downloads);
        var payload = await updater.DownloadAsync(update, Dir("installed"));
        Assert.Equal(1, server.Downloads);
        Assert.False(update.SizeIsUpperBound);
        Assert.Equal("new", File.ReadAllText(Path.Combine(payload, "LiveAI.exe")));
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        entry.Write(Encoding.UTF8.GetBytes(content));
    }

    private static string Sha256OfText(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void Write(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>The installed copy, with an app-files.json of its own, as an install would have.</summary>
    private string Installed(Dictionary<string, string> files, string version = "1.0.0")
    {
        var directory = Dir("installed");
        foreach (var (name, content) in files) Write(directory, name, content);
        var manifest = new AppFileManifest
        {
            Version = version,
            Files = files.Select(f => new AppFileEntry { Path = f.Key, Size = f.Value.Length, Sha256 = Sha256OfText(f.Value) }).ToList(),
        };
        File.WriteAllText(Path.Combine(directory, AppFileManifest.FileName), JsonSerializer.Serialize(manifest));
        return directory;
    }

    [Fact]
    public async Task The_index_lists_every_file_and_where_it_sits()
    {
        var package = BuildPackage("index.zip", new() { ["LiveAI.exe"] = "one", ["lib/a.dll"] = "two" });
        var index = await ZipIndex.ReadAsync(new LocalRemoteFile(package));

        Assert.Equal(3, index.Entries.Count);
        Assert.Equal(AppFileManifest.FileName, index.Entries[^1].Name); // written last, next to the index
        Assert.NotNull(index.Find("lib/a.dll"));
        // Entries are stored in order, so each one's bytes end where the next one's header starts.
        Assert.True(index.RegionEnd(0) > index.Entries[0].HeaderOffset);
        Assert.Equal(index.Entries[1].HeaderOffset, index.RegionEnd(0));
    }

    [Fact]
    public async Task Only_the_changed_file_is_fetched()
    {
        var installed = Installed(new() { ["LiveAI.exe"] = "version one", ["runtimes/big.dll"] = new string('x', 50_000) });
        var package = BuildPackage("update.zip", new()
        {
            ["LiveAI.exe"] = "version two",
            ["runtimes/big.dll"] = new string('x', 50_000),
        });

        var payload = Path.Combine(_root, "payload");
        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, payload);

        Assert.Equal(1, result.ChangedFiles);
        Assert.Equal(2, result.TotalFiles);
        Assert.Equal(1, result.Requests);
        // The unchanged 50 KB file is not in the payload, and not in what was fetched.
        Assert.False(File.Exists(Path.Combine(payload, "runtimes/big.dll")));
        Assert.True(result.FetchedBytes < 1000);
        Assert.Equal("version two", File.ReadAllText(Path.Combine(payload, "LiveAI.exe")));

        // The payload is a normal update payload, so applying it is the same as before.
        Assert.Empty(AppUpdateService.MissingFiles(payload, installed));
        AppUpdateService.Apply(payload, installed);
        Assert.Equal("version two", File.ReadAllText(Path.Combine(installed, "LiveAI.exe")));
    }

    [Fact]
    public async Task Any_installed_version_updates_from_the_newest_package_alone()
    {
        // Two releases back: this install missed the file b.dll gained and the change to a.dll.
        var installed = Installed(new() { ["LiveAI.exe"] = "v1", ["a.dll"] = "a1" });
        var package = BuildPackage("newest.zip", new()
        {
            ["LiveAI.exe"] = "v3",
            ["a.dll"] = "a2",
            ["b.dll"] = "added in v2",
        }, version: "1.2.0");

        var payload = Path.Combine(_root, "payload");
        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, payload);

        Assert.Equal(3, result.ChangedFiles);
        AppUpdateService.Apply(payload, installed);
        Assert.Equal("v3", File.ReadAllText(Path.Combine(installed, "LiveAI.exe")));
        Assert.Equal("a2", File.ReadAllText(Path.Combine(installed, "a.dll")));
        Assert.Equal("added in v2", File.ReadAllText(Path.Combine(installed, "b.dll")));
    }

    [Fact]
    public async Task Files_next_to_each_other_share_one_request()
    {
        var installed = Installed(new() { ["a"] = "1", ["b"] = "1", ["c"] = "1" });
        var package = BuildPackage("neighbours.zip", new() { ["a"] = "2", ["b"] = "2", ["c"] = "2" });

        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, Path.Combine(_root, "payload"));

        Assert.Equal(3, result.ChangedFiles);
        Assert.Equal(1, result.Requests);
    }

    [Fact]
    public async Task An_install_that_is_already_current_fetches_nothing()
    {
        var installed = Installed(new() { ["LiveAI.exe"] = "same", ["a.dll"] = "same too" });
        var package = BuildPackage("same.zip", new() { ["LiveAI.exe"] = "same", ["a.dll"] = "same too" });

        var payload = Path.Combine(_root, "payload");
        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, payload);

        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(0, result.FetchedBytes);
        // Only the new version's file list is written, so the version on disk still moves forward.
        Assert.True(File.Exists(Path.Combine(payload, AppFileManifest.FileName)));
    }

    [Fact]
    public async Task A_package_whose_file_list_is_not_last_is_still_read()
    {
        var installed = Installed(new() { ["LiveAI.exe"] = "v1" });
        var package = BuildPackage("first.zip", new() { ["LiveAI.exe"] = "v2" }, manifestLast: false);

        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, Path.Combine(_root, "payload"));
        Assert.Equal(1, result.ChangedFiles);
    }

    [Fact]
    public async Task Too_much_changed_sends_the_updater_to_the_whole_download()
    {
        // The release replaced the one file that is nearly the whole package, so fetching it piece by
        // piece would download almost all of it anyway, with the index read on top.
        var installed = Installed(new() { ["big.dll"] = Noise(1, 200_000), ["small.txt"] = "unchanged" });
        var package = BuildPackage("all.zip", new() { ["big.dll"] = Noise(2, 200_000), ["small.txt"] = "unchanged" });

        await Assert.ThrowsAsync<TooMuchChangedException>(() =>
            RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, Path.Combine(_root, "payload")));
    }

    /// <summary>Text that barely compresses, so a test's sizes are about what they look like.</summary>
    private static string Noise(int seed, int length)
    {
        var random = new Random(seed);
        var builder = new StringBuilder(length);
        for (var i = 0; i < length; i++) builder.Append((char)('!' + random.Next(0, 90)));
        return builder.ToString();
    }

    [Fact]
    public async Task A_file_that_is_not_a_package_is_refused()
    {
        var path = Path.Combine(Dir("packages"), "not-a-zip.bin");
        await File.WriteAllBytesAsync(path, new byte[5000]);

        await Assert.ThrowsAsync<RangeUpdateException>(() =>
            RangeUpdate.PrepareAsync(new LocalRemoteFile(path), Dir("installed"), Path.Combine(_root, "payload")));
    }

    [Fact]
    public async Task A_damaged_package_is_caught_by_the_hashes()
    {
        var installed = Installed(new() { ["LiveAI.exe"] = "v1", ["pad.dll"] = new string('p', 20_000) });
        var package = BuildPackage("damaged.zip", new() { ["LiveAI.exe"] = "v2", ["pad.dll"] = new string('p', 20_000) });

        // Flip a byte inside the changed entry's compressed data.
        var index = await ZipIndex.ReadAsync(new LocalRemoteFile(package));
        var entry = index.Find("LiveAI.exe")!;
        var bytes = await File.ReadAllBytesAsync(package);
        var dataStart = (int)entry.HeaderOffset + 30 + Encoding.UTF8.GetByteCount(entry.Name);
        bytes[dataStart] ^= 0xFF;
        await File.WriteAllBytesAsync(package, bytes);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, Path.Combine(_root, "payload")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
