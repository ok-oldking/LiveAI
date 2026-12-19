using System.Diagnostics;
using System.Security.Principal;
using LiveAI.Core.Platform;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace LiveAI.Platform.Windows;

public sealed class WindowsDesktop : IDesktopIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "LiveAI";
    private nint _rememberedWindow;

    public static PlatformServices CreateServices() => new(
        new WindowsHotkeyService(), new WindowsScreenCapture(), new WindowsAudioOutput(), new WindowsDesktop(), new WindowsMicrophone(),
        WindowsVoice.Installed());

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

    public string? FindBundledCodex()
    {
        // Ask Windows for the current user's registration, including installs on other drives.
        const string family = "OpenAI.Codex_2p2nqsd0c76g0";
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser("", family))
            {
                if (package.IsResourcePackage || package.IsFramework) continue;
                var file = Path.Combine(package.InstalledPath, "app", "resources", "codex.exe");
                if (File.Exists(file)) return file;
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Runtime.InteropServices.COMException)
        {
            LiveAI.Core.Diagnostics.Log.Warning($"Could not locate Codex Desktop ({error.GetType().Name}). Trying PATH.");
        }
        return null;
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
