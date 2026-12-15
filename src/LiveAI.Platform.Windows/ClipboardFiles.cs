using System.Runtime.InteropServices;
using System.Text;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Platform.Windows;

/// <summary>Temporary file list or prompt for the desktop Paste menu.</summary>
internal sealed class ClipboardFiles : IDisposable
{
    private readonly List<(uint Format, byte[] Data)> _saved = [];
    private readonly Guid _marker = Guid.NewGuid();
    private static readonly uint MarkerFormat = RegisterClipboardFormat("LiveAI.TemporaryPaste");
    private uint _sequence;
    public bool IsCurrent => GetClipboardSequenceNumber() == _sequence;

    public static ClipboardFiles Copy(IReadOnlyList<string> paths, string? text)
    {
        var files = new ClipboardFiles();
        WithClipboard(() =>
        {
            files.Save();
            if (!EmptyClipboard()) throw new InvalidOperationException();
            try
            {
                Put(RegisterClipboardFormat("CanIncludeInClipboardHistory"), new byte[4]);
                Put(RegisterClipboardFormat("CanUploadToCloudClipboard"), new byte[4]);
                Put(MarkerFormat, files._marker.ToByteArray());
                if (text == null) Put(15, FileDrop(paths));
                else Put(13, Encoding.Unicode.GetBytes(text + "\0"));
            }
            catch
            {
                files.Restore();
                throw;
            }
        });
        // CloseClipboard may synthesize additional formats and advance the sequence.
        files._sequence = GetClipboardSequenceNumber();
        return files;
    }

    private static byte[] FileDrop(IReadOnlyList<string> paths)
    {
        // DROPFILES, followed by a double-NUL terminated list of UTF-16 paths.
        var names = Encoding.Unicode.GetBytes(string.Join('\0', paths) + "\0\0");
        var drop = new byte[20 + names.Length];
        drop[0] = 20;
        drop[16] = 1;
        names.CopyTo(drop, 20);
        return drop;
    }

    private void Save()
    {
        // Support ordinary text, HTML, images and file copies. Fail before clearing
        // owner-rendered handles (metafiles, palettes, private formats, etc.).
        var remaining = 64 * 1024 * 1024;
        // If enumeration fails partway through, do not overwrite the clipboard.
        var count = CountClipboardFormats();
        int found = 0;
        for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
        {
            found++;
            if (format == 2 && (IsClipboardFormatAvailable(8) || IsClipboardFormatAvailable(17))) continue;
            if (format < 0xC000 && format is not (1 or 7 or 8 or 13 or 15 or 16 or 17))
                throw new NotSupportedException();
            var memory = GetClipboardData(format);
            var length = checked((int)GlobalSize(memory));
            if (length == 0 || length > remaining) throw new NotSupportedException();
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw new InvalidOperationException();
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(pointer, bytes, 0, length);
                _saved.Add((format, bytes));
                remaining -= length;
            }
            finally { GlobalUnlock(memory); }
        }
        if (found != count) throw new InvalidOperationException();
    }

    private static void Put(uint format, byte[] bytes)
    {
        var memory = GlobalAlloc(2, (nuint)bytes.Length);
        if (memory == 0) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw new InvalidOperationException();
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (format == 0 || SetClipboardData(format, memory) == 0) throw new InvalidOperationException();
            memory = 0; // Clipboard owns the handle.
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    private static void WithClipboard(Action action)
    {
        // A message-only HWND provides clipboard ownership even in a GUI process
        // without a console. Create and destroy it on the same worker thread.
        var owner = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        if (owner == 0) throw new InvalidOperationException();
        try
        {
            for (int i = 0; !OpenClipboard(owner); i++)
            {
                if (i == 30) throw new TimeoutException();
                Thread.Sleep(15);
            }
            try { action(); }
            finally { CloseClipboard(); }
        }
        finally { DestroyWindow(owner); }
    }

    private void Restore()
    {
        if (!EmptyClipboard()) throw new InvalidOperationException();
        foreach (var (format, data) in _saved) Put(format, data);
    }

    private bool OwnsClipboard()
    {
        var memory = GetClipboardData(MarkerFormat);
        if (memory == 0 || GlobalSize(memory) < 16) return false;
        var pointer = GlobalLock(memory);
        if (pointer == 0) return false;
        try { return Marshal.PtrToStructure<Guid>(pointer) == _marker; }
        finally { GlobalUnlock(memory); }
    }

    public void Dispose()
    {
        try { WithClipboard(() => { if (OwnsClipboard()) Restore(); }); }
        catch (Exception error) { Log.Warning($"Clipboard restore failed ({error.HResult})."); }
        finally { _saved.Clear(); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint ex, string name, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern int CountClipboardFormats();
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
}
