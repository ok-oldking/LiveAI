using System.Runtime.InteropServices;
using LiveAI.Core.Platform;
using SkiaSharp;

namespace LiveAI.Platform.Windows;

/// <summary>GDI capture of displays and windows, encoded as lossless WebP for upload.</summary>
public sealed class WindowsScreenCapture : IScreenCapture
{
    private const int MaxEdge = 1920;
    private static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    public IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded)
    {
        var sources = new List<CaptureSource>();
        var displays = Displays();
        for (var i = 0; i < displays.Count; i++)
        {
            var (handle, rect) = displays[i];
            var title = displays.Count == 1 ? "Whole screen" : $"Screen {i + 1}";
            sources.Add(new CaptureSource($"display:{i + 1}", CaptureKind.Display, title, handle, $"{rect.Width}×{rect.Height}"));
        }
        var windows = new List<(CaptureSource Source, int Area)>();
        var paths = new Dictionary<uint, string>();
        Native.EnumWindows((hwnd, _) =>
        {
            var source = Describe(hwnd, excluded, paths, out var area);
            if (source is not null) windows.Add((source, area));
            return true;
        }, 0);
        sources.AddRange(windows.OrderByDescending(w => w.Area).Select(w => w.Source));
        return sources;
    }

    public CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded) =>
        Describe(Native.GetForegroundWindow(), excluded, new Dictionary<uint, string>(), out _);

    private static CaptureSource? Describe(nint hwnd, IReadOnlySet<nint> excluded, Dictionary<uint, string> paths, out int area)
    {
        area = 0;
        if (hwnd == 0 || excluded.Contains(hwnd) || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return null;
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out var cloaked, 4) == 0 && cloaked != 0) return null;
        var className = Native.ClassName(hwnd);
        if (ShellClasses.Contains(className)) return null;
        var title = Native.WindowText(hwnd).Trim();
        if (title.Length == 0 || !Native.GetWindowRect(hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return null;
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (monitor == 0 || !Native.GetMonitorInfo(monitor, ref info)) return null;
        // Skip tool windows and popups: only windows covering an eighth of their screen.
        if ((long)rect.Width * rect.Height <= (long)info.rcMonitor.Width * info.rcMonitor.Height / 8) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        if (!paths.TryGetValue(pid, out var path)) paths[pid] = path = Native.ProcessPath(pid);
        area = rect.Width * rect.Height;
        var executable = Path.GetFileName(path);
        // The executable and class identify the window across restarts; titles often change.
        var key = $"window:{executable.ToLowerInvariant()}|{className}";
        return new CaptureSource(key, CaptureKind.Window, title, hwnd, $"{executable} · {rect.Width}×{rect.Height}");
    }

    private static List<(nint Handle, Native.RECT Rect)> Displays()
    {
        var displays = new List<(nint, Native.RECT)>();
        Native.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Native.RECT rect, nint _) =>
        {
            displays.Add((monitor, rect));
            return true;
        }, 0);
        return displays;
    }

    public byte[] CaptureWebp(CaptureSource source, bool includeCursor)
    {
        using var bitmap = source.Kind switch
        {
            CaptureKind.Display => CaptureDisplay(source, includeCursor),
            _ => CaptureWindow(source, includeCursor),
        };
        using var scaled = Scale(bitmap);
        using var data = scaled.Encode(SKEncodedImageFormat.Webp, 100)
            ?? throw new InvalidOperationException("The screenshot could not be encoded");
        return data.ToArray();
    }

    private static SKBitmap CaptureDisplay(CaptureSource source, bool includeCursor)
    {
        var displays = Displays();
        var index = int.TryParse(source.Key.AsSpan("display:".Length), out var n) ? n - 1 : 0;
        if (index < 0 || index >= displays.Count) index = 0;
        var rect = displays[index].Rect;
        return CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false,
            includeCursor ? (rect.Left, rect.Top) : null);
    }

    private static SKBitmap CaptureWindow(CaptureSource source, bool includeCursor)
    {
        if (!Native.IsWindow(source.Handle) || !Native.GetWindowRect(source.Handle, out var rect))
            throw new InvalidOperationException("The selected window is no longer available");
        // A window in front is read from the screen, which works for games and video;
        // a covered one is asked to draw itself.
        if (Native.GetForegroundWindow() == source.Handle)
            return CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false,
                includeCursor ? (rect.Left, rect.Top) : null);
        return CaptureBitmap(source.Handle, 0, 0, rect.Width, rect.Height, renderFull: true,
            includeCursor ? (rect.Left, rect.Top) : null);
    }

    private static unsafe SKBitmap CaptureBitmap(nint hwnd, int left, int top, int width, int height, bool renderFull, (int X, int Y)? cursorOrigin)
    {
        if (width <= 0 || height <= 0) throw new InvalidOperationException($"Invalid capture size: {width}×{height}");
        var sourceDc = hwnd != 0 ? Native.GetWindowDC(hwnd) : Native.GetDC(0);
        if (sourceDc == 0) throw new InvalidOperationException("Could not read the screen");
        var memoryDc = Native.CreateCompatibleDC(sourceDc);
        var hBitmap = Native.CreateCompatibleBitmap(sourceDc, width, height);
        var previous = Native.SelectObject(memoryDc, hBitmap);
        try
        {
            var captured = renderFull && Native.PrintWindow(hwnd, memoryDc, Native.PW_RENDERFULLCONTENT);
            if (!captured) captured = Native.BitBlt(memoryDc, 0, 0, width, height, sourceDc, left, top, Native.SRCCOPY | Native.CAPTUREBLT);
            if (!captured) throw new InvalidOperationException("The screen could not be captured");
            if (cursorOrigin is { } origin) DrawCursor(memoryDc, origin.X, origin.Y);

            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            var header = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(), biWidth = width, biHeight = -height,
                biPlanes = 1, biBitCount = 32, biSizeImage = width * height * 4,
            };
            var lines = Native.GetDIBits(memoryDc, hBitmap, 0, (uint)height, (void*)bitmap.GetPixels(), ref header, 0);
            if (lines != height) { bitmap.Dispose(); throw new InvalidOperationException("The captured pixels could not be read"); }
            // GDI leaves alpha at zero; mark every pixel opaque.
            var pixels = (uint*)bitmap.GetPixels();
            for (long i = 0, count = (long)width * height; i < count; i++) pixels[i] |= 0xFF000000;
            return bitmap;
        }
        finally
        {
            Native.SelectObject(memoryDc, previous);
            Native.DeleteObject(hBitmap);
            Native.DeleteDC(memoryDc);
            Native.ReleaseDC(hwnd, sourceDc);
        }
    }

    /// <summary>Composite the visible cursor at its hotspot before scaling.</summary>
    private static void DrawCursor(nint dc, int originX, int originY)
    {
        var info = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref info) || (info.flags & Native.CURSOR_SHOWING) == 0 || info.hCursor == 0) return;
        var cursor = Native.CopyIcon(info.hCursor);
        if (cursor == 0) return;
        try
        {
            if (!Native.GetIconInfo(cursor, out var icon)) return;
            try
            {
                Native.DrawIconEx(dc, info.ptScreenPos.X - originX - icon.xHotspot, info.ptScreenPos.Y - originY - icon.yHotspot,
                    cursor, 0, 0, 0, 0, Native.DI_NORMAL);
            }
            finally
            {
                if (icon.hbmMask != 0) Native.DeleteObject(icon.hbmMask);
                if (icon.hbmColor != 0) Native.DeleteObject(icon.hbmColor);
            }
        }
        finally { Native.DestroyCursor(cursor); }
    }

    private static SKBitmap Scale(SKBitmap bitmap)
    {
        var longest = Math.Max(bitmap.Width, bitmap.Height);
        if (longest <= MaxEdge) return bitmap.Copy();
        var factor = MaxEdge / (double)longest;
        var info = new SKImageInfo((int)Math.Round(bitmap.Width * factor), (int)Math.Round(bitmap.Height * factor), SKColorType.Bgra8888, SKAlphaType.Opaque);
        return bitmap.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell));
    }
}
