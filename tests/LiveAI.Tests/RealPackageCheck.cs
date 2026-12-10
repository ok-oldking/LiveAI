using System.Text.Json;
using LiveAI.Core.Updates;

namespace LiveAI.Tests;

/// <summary>
/// The whole chain on real packages, which CI does not build: it runs only when pointed at two output
/// folders of tools\build-release.ps1, an older one and a newer one. It reads the changed files out of
/// the newer release's full package the way an update does, applies them over a copy of the older
/// install, and checks every file of the new version against its hash.
/// <code>
/// ./tools/build-release.ps1 -Version 0.1.0 -SkipSetup -OutputDir dist1
/// ./tools/build-release.ps1 -Version 0.1.1 -SkipSetup -OutputDir dist2
/// $env:LIVEAI_DIST1='dist1'; $env:LIVEAI_DIST2='dist2'; dotnet test --filter RealPackageCheck
/// </code>
/// </summary>
public class RealPackageCheck
{
    [SkippableFact]
    public async Task Read_the_real_package_and_apply_what_changed()
    {
        var dist1 = Environment.GetEnvironmentVariable("LIVEAI_DIST1");
        var dist2 = Environment.GetEnvironmentVariable("LIVEAI_DIST2");
        Skip.If(dist1 is null || dist2 is null);

        var installed = Path.Combine(Path.GetTempPath(), "liveai-real-" + Guid.NewGuid().ToString("N")[..8]);
        CopyTree(Path.Combine(dist1!, "publish"), installed);

        var package = Directory.GetFiles(dist2!, "*-full.zip").Single();
        var payload = installed + "-payload";

        var result = await RangeUpdate.PrepareAsync(new LocalRemoteFile(package), installed, payload);

        // The point of the exercise: a small part of a large package.
        var packageSize = new FileInfo(package).Length;
        Assert.True(result.ChangedFiles > 0 && result.ChangedFiles < result.TotalFiles,
            $"{result.ChangedFiles} of {result.TotalFiles} files changed");
        Assert.True(result.FetchedBytes < packageSize / 10,
            $"fetched {result.FetchedBytes} of {packageSize} bytes");

        Assert.Empty(AppUpdateService.MissingFiles(payload, installed));
        AppUpdateService.Apply(payload, installed);

        var expected = JsonSerializer.Deserialize<AppFileManifest>(
            File.ReadAllText(Directory.GetFiles(dist2!, "*-files.json").Single()))!;
        foreach (var entry in expected.Files)
        {
            var path = Path.Combine(installed, entry.Path);
            Assert.True(File.Exists(path), entry.Path);
            Assert.Equal(entry.Sha256, AppFileManifest.Sha256(path));
        }

        Directory.Delete(installed, recursive: true);
        Directory.Delete(payload, recursive: true);
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
