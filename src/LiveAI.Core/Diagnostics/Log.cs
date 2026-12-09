using System.Collections.Concurrent;
using System.Text;

namespace LiveAI.Core.Diagnostics;

public enum LogLevel { Debug, Info, Warning, Error }

/// <summary>A small thread-safe file logger; one file per day, kept for a week.</summary>
public static class Log
{
    private static readonly BlockingCollection<string> Queue = new(4096);
    private static readonly Thread Writer;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static event Action<LogLevel, string>? Written;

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

    private static void WriteLoop()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            foreach (var old in Directory.GetFiles(AppPaths.LogDirectory, "liveai-*.log"))
                if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-7)) File.Delete(old);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                var path = Path.Combine(AppPaths.LogDirectory, $"liveai-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
