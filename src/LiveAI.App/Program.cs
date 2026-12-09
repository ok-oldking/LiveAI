using Avalonia;
using LiveAI.Core.Diagnostics;
using LiveAI.Platform.Windows;

namespace LiveAI.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // --config-dir keeps a separate settings folder, e.g. to try the UI with --demo.
        var configIndex = Array.IndexOf(args, "--config-dir");
        if (configIndex >= 0 && configIndex + 1 < args.Length) LiveAI.Core.AppPaths.ConfigDirectory = Path.GetFullPath(args[configIndex + 1]);

        // One LiveAI at a time: two would fight over the browser profile and the shortcuts.
        using var instance = new Mutex(initiallyOwned: true, @"Local\LiveAI.SingleInstance." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(LiveAI.Core.AppPaths.ConfigDirectory.ToLowerInvariant())))[..16], out var first);
        if (!first) return 0;

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        Log.AppVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        Log.Info($"LiveAI {Log.AppVersion} starting");

        // The only head today. A macOS or Linux build adds its own PlatformServices here.
        App.PlatformFactory = OperatingSystem.IsWindows()
            ? WindowsDesktop.CreateServices
            : () => throw new PlatformNotSupportedException("LiveAI currently runs on Windows only.");
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the XAML previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
#if DEBUG
        .WithDeveloperTools()
#endif
        .WithInterFont()
        .LogToTrace();
}
