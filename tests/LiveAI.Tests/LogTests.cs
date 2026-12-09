using LiveAI.Core.Diagnostics;

namespace LiveAI.Tests;

public class LogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("liveai-log-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Touch(DateTime day, string text = "line")
    {
        var path = Path.Combine(_folder, Log.FileName(day));
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void KeepsTheLastSevenDaysOfLogs()
    {
        var now = new DateTime(2026, 12, 10, 9, 0, 0);
        var kept = Touch(now.AddDays(-6));
        var dropped = Touch(now.AddDays(-7));
        var today = Touch(now);
        File.WriteAllText(Path.Combine(_folder, "other.txt"), "not a log");

        Log.DeleteOldFiles(_folder, now);

        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(today));
        Assert.False(File.Exists(dropped));
        Assert.True(File.Exists(Path.Combine(_folder, "other.txt")));
    }

    [Fact]
    public void ExportsTheLatestDaysLogsWithTheVersionInTheName()
    {
        var now = new DateTime(2026, 12, 10, 9, 30, 0);
        Touch(now.AddDays(-1), "yesterday");
        Touch(now, "today");
        var output = Directory.CreateDirectory(Path.Combine(_folder, "out")).FullName;

        var result = LogExport.Export(_folder, "1.2.3", output, now: now);

        Assert.Equal(Path.Combine(output, "liveai-logs-1.2.3-20261210-093000.7z"), result.ArchivePath);
        Assert.True(result.SizeBytes > 0);
        Assert.Equal(DateOnly.FromDateTime(now), result.Day);
        Assert.Equal(1, result.FileCount);
    }

    [Fact]
    public void ExportFailsWithoutLogs() =>
        Assert.Throws<InvalidOperationException>(() => LogExport.Export(Path.Combine(_folder, "none"), "1.0.0", _folder));
}
