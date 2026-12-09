using System.Collections.Concurrent;
using System.Text;

namespace LiveAI.Core.Diagnostics;

public enum LogLevel { Debug, Info, Warning, Error }

/// <summary>
/// A small thread-safe file logger: one file per day, each started with the app's version,
/// and files older than <see cref="KeepDays"/> days are deleted.
/// </summary>
public static class Log
{
    public const int KeepDays = 7;
    public const string FilePrefix = "liveai-";
    private static readonly BlockingCollection<string> Queue = new(4096);
    private static readonly Thread Writer;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static event Action<LogLevel, string>? Written;

    /// <summary>The app's version, written at the top of each log file this run writes to.</summary>
    public static string AppVersion { get; set; } =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";

    static Log()
    {
        Writer = new Thread(WriteLoop) { IsBackground = true, Name = "log-writer" };
        Writer.Start();
    }

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warning(string message) => Write(LogLevel.Warning, message);
    public static void Error(string message, Exception? error = null) =>
        Write(LogLevel.Error, error is null ? message : $"{message}: {error}");

    public static void Write(LogLevel level, string message)
    {
        if (level < MinimumLevel) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-7}] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        Queue.TryAdd(line);
        Written?.Invoke(level, message);
    }

    public static string FileName(DateTime day) => $"{FilePrefix}{day:yyyyMMdd}.log";

    /// <summary>The day a log file is for, from its name, or its last write time.</summary>
    public static DateOnly FileDate(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        return stem.Length >= 8 && DateOnly.TryParseExact(stem[^8..], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var day)
            ? day
            : DateOnly.FromDateTime(File.GetLastWriteTime(path));
    }

    /// <summary>Delete log files for days before the last <see cref="KeepDays"/> (today included).</summary>
    public static void DeleteOldFiles(string directory, DateTime now)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var oldest = DateOnly.FromDateTime(now).AddDays(-(KeepDays - 1));
            foreach (var file in Directory.GetFiles(directory, FilePrefix + "*.log"))
                if (FileDate(file) < oldest)
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WriteLoop()
    {
        var openDay = DateOnly.MinValue;
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                var now = DateTime.Now;
                var path = Path.Combine(AppPaths.LogDirectory, FileName(now));
                var text = line + Environment.NewLine;
                if (DateOnly.FromDateTime(now) != openDay)
                {
                    // A new day (or this run's first line): drop old files and say which version wrote this one.
                    openDay = DateOnly.FromDateTime(now);
                    Directory.CreateDirectory(AppPaths.LogDirectory);
                    DeleteOldFiles(AppPaths.LogDirectory, now);
                    text = $"{now:yyyy-MM-dd HH:mm:ss.fff} [Info   ] ==== LiveAI {AppVersion} · " +
                           $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} · pid {Environment.ProcessId} ====" +
                           Environment.NewLine + text;
                }
                File.AppendAllText(path, text, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
