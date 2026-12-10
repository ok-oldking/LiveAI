using System.Text.Json;
using LiveAI.Core.Updates;

namespace LiveAI.Tests;

public class VersionTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData(null, "")]
    public void Normalize_drops_the_tag_prefix(string? raw, string expected) => Assert.Equal(expected, Versions.Normalize(raw));

    [Theory]
    [InlineData("1.2.4", "1.2.3", 1)]
    [InlineData("1.2.3", "1.2.3", 0)]
    [InlineData("v1.3.0", "1.2.9", 1)]
    [InlineData("1.2.3", "1.10.0", -1)]
    // A prerelease is older than the release it leads to, and newer than the version before it.
    [InlineData("1.2.3-beta.1", "1.2.3", -1)]
    [InlineData("1.2.3-beta.2", "1.2.3-beta.1", 1)]
    [InlineData("1.2.3", "0.1.0-ci.7", 1)]
    public void Compare_orders_releases_and_prereleases(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(Versions.Compare(a, b)));

    [Fact]
    public void An_unparseable_version_is_the_oldest() => Assert.True(Versions.Compare("1.0.0", "not-a-version") > 0);
}

public class ChangelogTests
{
    private const string Changelog = """
        # Changelog

        ## v1.2.0

        - Later work.

        ## v1.1.0

        - Earlier work.

        ## v1.0.0

        - The first release.
        """;

    [Fact]
    public void Notes_cover_every_version_the_user_skipped()
    {
        var notes = AppUpdateService.ChangelogNotes(Changelog, current: "1.0.0", latest: "1.2.0");
        Assert.Contains("Later work.", notes);
        Assert.Contains("Earlier work.", notes);
        Assert.DoesNotContain("The first release.", notes);
    }

    [Fact]
    public void Notes_stop_at_the_version_being_offered()
    {
        var notes = AppUpdateService.ChangelogNotes(Changelog, current: "1.0.0", latest: "1.1.0");
        Assert.DoesNotContain("Later work.", notes);
        Assert.Contains("Earlier work.", notes);
    }

    [Fact]
    public void Notes_are_empty_when_nothing_is_newer() =>
        Assert.Equal("", AppUpdateService.ChangelogNotes(Changelog, current: "1.2.0", latest: "1.2.0"));
}

public class MirrorChyanTests
{
    [Fact]
    public void The_url_asks_for_an_incremental_package_for_the_installed_version()
    {
        var url = MirrorChyan.BuildUrl("LiveAI", "abc123", "v1.2.3");
        Assert.StartsWith("https://mirrorchyan.com/api/resources/LiveAI/latest?", url);
        Assert.Contains("cdk=abc123", url);
        Assert.Contains("current_version=v1.2.3", url);
        Assert.Contains("os=win", url);
    }

    [Fact]
    public void An_expired_cdk_is_explained_rather_than_shown_as_a_code() =>
        Assert.DoesNotContain("7001", MirrorChyan.Describe(7001, null));
}

public class AssetSelectionTests
{
    private static GitHubAsset Asset(string name) => new() { Name = name, BrowserDownloadUrl = "https://example.invalid/" + name };

    [Fact]
    public void The_update_and_full_packages_are_told_apart()
    {
        List<GitHubAsset> assets =
        [
            Asset("LiveAI-v1.2.3-setup.exe"), Asset("LiveAI-v1.2.3-full.7z"),
            Asset("LiveAI-v1.2.3-update.7z"), Asset("SHA256SUMS.txt"),
        ];
        Assert.Equal("LiveAI-v1.2.3-update.7z", GitHubReleases.SelectAsset(assets, AppUpdateService.IncrementalPattern)?.Name);
        Assert.Equal("LiveAI-v1.2.3-full.7z", GitHubReleases.SelectAsset(assets, AppUpdateService.FullPattern)?.Name);
    }

    [Fact]
    public void A_release_without_packages_selects_nothing() =>
        Assert.Null(GitHubReleases.SelectAsset([Asset("LiveAI-v1.2.3-setup.exe")], AppUpdateService.IncrementalPattern));
}

/// <summary>
/// The incremental update itself, on a small tree: an installed version, a package holding only what
/// changed, and the file list that says what the new version consists of.
/// </summary>
public class IncrementalUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "liveai-update-" + Guid.NewGuid().ToString("N")[..8]);

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Write(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Writes an app-files.json describing every file currently in <paramref name="directory"/>.</summary>
    private static void WriteManifest(string directory, string version, string manifestInto)
    {
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(directory, file).Replace('\\', '/'))
            .Where(relative => relative != AppFileManifest.FileName)
            .Order(StringComparer.Ordinal)
            .Select(relative => new AppFileEntry
            {
                Path = relative,
                Size = new FileInfo(Path.Combine(directory, relative)).Length,
                Sha256 = AppFileManifest.Sha256(Path.Combine(directory, relative)),
            })
            .ToList();
        File.WriteAllText(Path.Combine(manifestInto, AppFileManifest.FileName),
            JsonSerializer.Serialize(new AppFileManifest { Version = version, Files = files }));
    }

    [Fact]
    public void A_package_with_only_the_changed_file_is_enough_and_leaves_the_rest_alone()
    {
        var installed = Dir("installed");
        Write(installed, "LiveAI.exe", "v1");
        Write(installed, "runtimes/win-x64/native/big.dll", "unchanged");
        WriteManifest(installed, "1.0.0", installed);

        // The new version: only LiveAI.exe differs.
        var newVersion = Dir("new-version");
        Write(newVersion, "LiveAI.exe", "v2");
        Write(newVersion, "runtimes/win-x64/native/big.dll", "unchanged");

        var payload = Dir("payload");
        Write(payload, "LiveAI.exe", "v2");
        WriteManifest(newVersion, "1.1.0", payload);

        Assert.Empty(AppUpdateService.MissingFiles(payload, installed));

        AppUpdateService.Apply(payload, installed);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(installed, "LiveAI.exe")));
        Assert.Equal("unchanged", File.ReadAllText(Path.Combine(installed, "runtimes/win-x64/native/big.dll")));
        // The replaced file is kept as *.old until the next start, and listed for deletion.
        Assert.True(File.Exists(Path.Combine(installed, "LiveAI.exe.old")));
        Assert.Contains("LiveAI.exe.old", File.ReadAllText(Path.Combine(installed, AppUpdateService.CleanupListName)));
    }

    [Fact]
    public void A_file_the_installed_copy_does_not_have_sends_the_updater_to_the_full_package()
    {
        var installed = Dir("installed");
        Write(installed, "LiveAI.exe", "v1");
        WriteManifest(installed, "1.0.0", installed);

        // The new version also needs a library the installed copy never had (a release was skipped).
        var newVersion = Dir("new-version");
        Write(newVersion, "LiveAI.exe", "v3");
        Write(newVersion, "NewLibrary.dll", "added two releases ago");

        var payload = Dir("payload");
        Write(payload, "LiveAI.exe", "v3");
        WriteManifest(newVersion, "1.2.0", payload);

        Assert.Equal(["NewLibrary.dll"], AppUpdateService.MissingFiles(payload, installed));
    }

    [Fact]
    public void A_file_the_new_version_dropped_is_removed()
    {
        var installed = Dir("installed");
        Write(installed, "LiveAI.exe", "v1");
        Write(installed, "Obsolete.dll", "no longer shipped");
        WriteManifest(installed, "1.0.0", installed);

        var newVersion = Dir("new-version");
        Write(newVersion, "LiveAI.exe", "v2");

        var payload = Dir("payload");
        Write(payload, "LiveAI.exe", "v2");
        WriteManifest(newVersion, "1.1.0", payload);

        AppUpdateService.Apply(payload, installed);
        Assert.False(File.Exists(Path.Combine(installed, "Obsolete.dll")));
        Assert.True(File.Exists(Path.Combine(installed, "Obsolete.dll.old")));
    }

    [Fact]
    public void A_payload_without_a_file_list_is_refused()
    {
        var installed = Dir("installed");
        Write(installed, "LiveAI.exe", "v1");
        var payload = Dir("payload");
        Write(payload, "LiveAI.exe", "v2");

        Assert.Equal([AppFileManifest.FileName], AppUpdateService.MissingFiles(payload, installed));
    }

    [Fact]
    public void Cleanup_deletes_what_the_previous_update_left()
    {
        var installed = Dir("installed");
        Write(installed, "LiveAI.exe", "v2");
        Write(installed, "LiveAI.exe.old", "v1");
        File.WriteAllLines(Path.Combine(installed, AppUpdateService.CleanupListName),
            [Path.Combine(installed, "LiveAI.exe.old")]);

        AppUpdateService.CleanupAfterUpdate(installed);

        Assert.False(File.Exists(Path.Combine(installed, "LiveAI.exe.old")));
        Assert.False(File.Exists(Path.Combine(installed, AppUpdateService.CleanupListName)));
        Assert.Equal("v2", File.ReadAllText(Path.Combine(installed, "LiveAI.exe")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
