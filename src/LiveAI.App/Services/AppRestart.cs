using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using LiveAI.Core.Updates;

namespace LiveAI.App.Services;

/// <summary>Starts the updated LiveAI and closes this one.</summary>
public static class AppRestart
{
    /// <summary>Passed to the new instance with this process id, so it waits for this one to go away first.</summary>
    public const string WaitPidArgument = "--wait-pid";

    public static void Restart()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
            executable = Path.Combine(AppContext.BaseDirectory, AppUpdateService.AppExecutableName);

        Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
            // The single-instance mutex is still held by this process; the new one waits for it.
            ArgumentList = { WaitPidArgument, Environment.ProcessId.ToString() },
        });

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
        else Environment.Exit(0);
    }

    /// <summary>Waits for the old instance to exit, so its mutex and its files are free.</summary>
    public static void WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(timeout);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // Already gone.
        }
    }
}
