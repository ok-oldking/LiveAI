using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LiveAI.Core.Platform;
using Microsoft.Win32;

namespace LiveAI.Platform.Windows;

public sealed class WindowsDesktop : IDesktopIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "LiveAI";
    private nint _rememberedWindow;

    public static PlatformServices CreateServices() => new(
        new WindowsHotkeyService(), new WindowsScreenCapture(), new WindowsAudioOutput(), new WindowsDesktop(), new WindowsMicrophone());

    public void RememberForegroundWindow(IReadOnlySet<nint> ownWindows)
    {
        var window = Native.GetForegroundWindow();
        if (window != 0 && !ownWindows.Contains(window)) _rememberedWindow = window;
    }

    public void RestoreForegroundWindow()
    {
        if (_rememberedWindow != 0 && Native.IsWindow(_rememberedWindow)) Native.SetForegroundWindow(_rememberedWindow);
    }

    public nint ForegroundWindow() => Native.GetForegroundWindow();

    public void SetNoActivate(nint window, bool enabled)
    {
        var style = (long)Native.GetWindowLongPtr(window, Native.GWL_EXSTYLE);
        style = enabled ? style | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW : style & ~Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(window, Native.GWL_EXSTYLE, (nint)style);
    }

    public void ExcludeFromCapture(nint window, bool enabled) =>
        Native.SetWindowDisplayAffinity(window, enabled ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE);

    public void SetShownWithoutActivating(nint window, bool shown) =>
        Native.ShowWindow(window, shown ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);

    private static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    public bool FillsMonitorOf(nint window, nint sameMonitorAs)
    {
        if (window == 0 || ShellClasses.Contains(Native.ClassName(window)) || !Native.GetWindowRect(window, out var rect)) return false;
        var monitor = Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST);
        if (monitor == 0 || monitor != Native.MonitorFromWindow(sameMonitorAs, Native.MONITOR_DEFAULTTONEAREST)) return false;
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return false;
        var screen = info.rcMonitor;
        return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    public bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public nint ElevatedForegroundWindow()
    {
        if (IsElevated) return 0;
        var window = Native.GetForegroundWindow();
        if (window == 0) return 0;
        Native.GetWindowThreadProcessId(window, out var pid);
        // A process we cannot even query is almost always elevated.
        return pid != 0 && Native.IsProcessElevated(pid) is null or true && pid != Environment.ProcessId ? window : 0;
    }

    public string WindowTitle(nint window) => Native.WindowText(window);

    private ChildProcessJob? _childJob;

    public void EndWithApp(Process process)
    {
        try
        {
            _childJob ??= new ChildProcessJob();
            _childJob.Add(process);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            LiveAI.Core.Diagnostics.Log.Warning($"Could not tie process {process.Id} to LiveAI's lifetime: {error.Message}");
        }
    }

    public bool TryGetCursorPosition(out int x, out int y)
    {
        var ok = Native.GetCursorPos(out var point);
        (x, y) = (point.X, point.Y);
        return ok;
    }

    public void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public void RevealFile(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    public IReadOnlyList<InstalledBrowser> FindBrowsers()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            local,
        };
        var browsers = new List<InstalledBrowser>();
        void Add(string name, string channel, string relative, string userData)
        {
            var executable = programFiles.Select(root => Path.Combine(root, relative)).FirstOrDefault(File.Exists);
            if (executable is not null) browsers.Add(new InstalledBrowser(name, channel, executable, Path.Combine(local, userData)));
        }
        Add("Google Chrome", "chrome", @"Google\Chrome\Application\chrome.exe", @"Google\Chrome\User Data");
        Add("Microsoft Edge", "msedge", @"Microsoft\Edge\Application\msedge.exe", @"Microsoft\Edge\User Data");
        return browsers;
    }

    public bool StartWithSystem
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }
}
