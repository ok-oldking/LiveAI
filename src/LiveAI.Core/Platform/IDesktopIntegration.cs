namespace LiveAI.Core.Platform;

/// <summary>Small OS services that have no cross-platform API in .NET.</summary>
public interface IDesktopIntegration
{
    /// <summary>Remember the app in front so focus can go back to it (e.g. after a click on the overlay).</summary>
    void RememberForegroundWindow(IReadOnlySet<nint> ownWindows);
    void RestoreForegroundWindow();
    /// <summary>The window that has the keyboard focus now (0 if none).</summary>
    nint ForegroundWindow();

    /// <summary>Keep a window from taking focus when clicked, so the game keeps keyboard input.</summary>
    void SetNoActivate(nint window, bool enabled);

    /// <summary>Exclude a window from screenshots and screen sharing.</summary>
    void ExcludeFromCapture(nint window, bool enabled);

    /// <summary>
    /// Hide the window, or show it again without activating it, behind the UI framework's
    /// back. Hiding and showing makes the system composite the window anew (an HDR game
    /// coming to the front can leave a topmost window washed out).
    /// </summary>
    void SetShownWithoutActivating(nint window, bool shown);

    /// <summary>Whether <paramref name="window"/> fills the whole monitor <paramref name="sameMonitorAs"/> is on, as games do.</summary>
    bool FillsMonitorOf(nint window, nint sameMonitorAs);

    /// <summary>Whether this process can read keys of elevated apps (games run as admin).</summary>
    bool IsElevated { get; }
    /// <summary>The foreground window if it belongs to an elevated process we cannot see keys from, else 0.</summary>
    nint ElevatedForegroundWindow();
    /// <summary>A window's title ("" if it has none).</summary>
    string WindowTitle(nint window);

    /// <summary>The mouse position in screen pixels, for the pet's gaze.</summary>
    bool TryGetCursorPosition(out int x, out int y);
    void OpenUrl(string url);
    void OpenFolder(string path);
    /// <summary>Open the file's folder with the file selected.</summary>
    void RevealFile(string path);

    /// <summary>Installed Chromium browsers (Chrome first, then Edge).</summary>
    IReadOnlyList<InstalledBrowser> FindBrowsers();

    bool StartWithSystem { get; set; }

    /// <summary>
    /// End a helper process (the audio.cpp server) together with LiveAI, also when LiveAI
    /// crashes or is killed, so it does not keep holding GPU memory.
    /// </summary>
    void EndWithApp(System.Diagnostics.Process process);
}

/// <param name="Channel">The Playwright channel ("chrome" or "msedge").</param>
public sealed record InstalledBrowser(string Name, string Channel, string Executable, string UserDataDirectory);
