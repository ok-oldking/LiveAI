using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;

namespace LiveAI.Platform.Windows;

/// <summary>
/// Samples key state every 25 ms with GetAsyncKeyState instead of hooking input, so games
/// still receive every key. Hold actions fire after 300 ms; "add screenshot" fires on the
/// release of a lone tap, so typing capitals with a Shift binding never takes screenshots.
/// </summary>
public sealed class WindowsHotkeyService : IHotkeyService
{
    private const int PollMs = 25;
    private const int HoldDelayMs = 300;

    private readonly object _gate = new();
    private Dictionary<HotkeyAction, KeyCombination> _bindings = new();
    private readonly Dictionary<HotkeyAction, bool> _down = new();
    private readonly Dictionary<HotkeyAction, long?> _downSince = new();
    private readonly Dictionary<HotkeyAction, bool> _fired = new();
    private bool _tapSpoiled;
    private Thread? _thread;
    private volatile bool _running;

    public event Action<HotkeyAction>? Pressed;
    public event Action<HotkeyAction>? Released;

    public bool IsValidKey(string keyName) => KeyCombination.TryParse(keyName, out _);

    public void SetBindings(IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        var parsed = new Dictionary<HotkeyAction, KeyCombination>();
        foreach (var (action, name) in bindings)
            if (KeyCombination.TryParse(name, out var combination)) parsed[action] = combination;
            else if (!string.IsNullOrWhiteSpace(name)) Log.Warning($"Unknown shortcut {name!} for {action}");
        lock (_gate)
        {
            ReleaseAll();
            _bindings = parsed;
        }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "hotkeys", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(500);
        _thread = null;
        lock (_gate) ReleaseAll();
    }

    public void Dispose() => Stop();

    private void ReleaseAll()
    {
        foreach (var action in _fired.Where(f => f.Value).Select(f => f.Key).ToList())
            Released?.Invoke(action);
        _down.Clear();
        _downSince.Clear();
        _fired.Clear();
        _tapSpoiled = false;
    }

    private void Loop()
    {
        while (_running)
        {
            try { lock (_gate) Poll(); }
            catch (Exception error) { Log.Error("Hotkey polling failed", error); }
            Thread.Sleep(PollMs);
        }
    }

    private static bool IsDown(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private void Poll()
    {
        var now = Environment.TickCount64;
        foreach (var (action, binding) in _bindings)
        {
            var down = binding.IsPressed(IsDown);
            var wasDown = _down.GetValueOrDefault(action);
            if (action == HotkeyAction.AddScreenshot)
            {
                if (down)
                {
                    if (!wasDown) _tapSpoiled = false;
                    if (!_tapSpoiled && binding.OtherKeyDown(IsDown)) _tapSpoiled = true;
                }
                else if (wasDown && !_tapSpoiled && !binding.OtherKeyDown(IsDown))
                {
                    Pressed?.Invoke(action);
                }
            }
            else if (down)
            {
                if (!wasDown) _downSince[action] = now;
                if (!_fired.GetValueOrDefault(action) && now - (_downSince[action] ?? now) >= HoldDelayMs)
                {
                    _fired[action] = true;
                    Pressed?.Invoke(action);
                }
            }
            else
            {
                if (_fired.GetValueOrDefault(action)) Released?.Invoke(action);
                _fired[action] = false;
                _downSince[action] = null;
            }
            _down[action] = down;
        }
    }
}

/// <summary>A key with modifiers, written like "Right Alt", "F8" or "Ctrl+Shift+Space".</summary>
public sealed record KeyCombination(int VirtualKey, bool Control, bool Shift, bool Alt, bool Win, int[] SidedModifiers)
{
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private static readonly Dictionary<string, int> Sided = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Left Shift"] = 0xA0, ["Right Shift"] = 0xA1,
        ["Left Ctrl"] = 0xA2, ["Right Ctrl"] = 0xA3,
        ["Left Alt"] = 0xA4, ["Right Alt"] = 0xA5,
    };

    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backspace"] = 0x08, ["Tab"] = 0x09, ["Return"] = 0x0D, ["Enter"] = 0x0D, ["Pause"] = 0x13,
        ["CapsLock"] = 0x14, ["Caps Lock"] = 0x14, ["Esc"] = 0x1B, ["Escape"] = 0x1B, ["Space"] = 0x20,
        ["PgUp"] = 0x21, ["PageUp"] = 0x21, ["PgDown"] = 0x22, ["PageDown"] = 0x22, ["End"] = 0x23, ["Home"] = 0x24,
        ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28, ["Print"] = 0x2C, ["Ins"] = 0x2D,
        ["Insert"] = 0x2D, ["Del"] = 0x2E, ["Delete"] = 0x2E, ["NumLock"] = 0x90, ["ScrollLock"] = 0x91,
        ["`"] = 0xC0, ["-"] = 0xBD, ["="] = 0xBB, ["["] = 0xDB, ["]"] = 0xDD, ["\\"] = 0xDC, [";"] = 0xBA,
        ["'"] = 0xDE, [","] = 0xBC, ["."] = 0xBE, ["/"] = 0xBF,
        ["Shift"] = VK_SHIFT, ["Ctrl"] = VK_CONTROL, ["Alt"] = VK_MENU,
    };

    public static bool TryParse(string? text, out KeyCombination combination)
    {
        combination = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        // "+" alone is a key; otherwise it separates parts.
        var parts = text.Trim() == "+" ? ["+"] : text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        bool ctrl = false, shift = false, alt = false, win = false;
        var sided = new List<int>();
        var key = 0;
        foreach (var part in parts)
        {
            if (Sided.TryGetValue(part, out var sidedKey)) { sided.Add(sidedKey); continue; }
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control" when parts.Length > 1 && part != parts[^1]: ctrl = true; continue;
                case "shift" when parts.Length > 1 && part != parts[^1]: shift = true; continue;
                case "alt" when parts.Length > 1 && part != parts[^1]: alt = true; continue;
                case "win" or "meta" when parts.Length > 1 && part != parts[^1]: win = true; continue;
            }
            if (key != 0) return false;
            key = ParseKey(part);
            if (key == 0) return false;
        }
        if (key == 0)
        {
            if (sided.Count == 0) return false;
            key = sided[^1];
            sided.RemoveAt(sided.Count - 1);
        }
        combination = new KeyCombination(key, ctrl, shift, alt, win, sided.ToArray());
        return true;
    }

    private static int ParseKey(string part)
    {
        if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) return char.ToUpperInvariant(part[0]);
        if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part[1..], out var f) && f is >= 1 and <= 24)
            return 0x70 + f - 1;
        return Named.GetValueOrDefault(part);
    }

    private IEnumerable<int> Required => SidedModifiers.Append(VirtualKey);

    public bool IsPressed(Func<int, bool> isDown)
    {
        if (!isDown(VirtualKey) || !SidedModifiers.All(isDown)) return false;
        var required = Required.ToList();
        // AltGr reports a synthetic Ctrl on Windows.
        var altGr = required.Contains(0xA5) && isDown(0xA5);
        var ctrlOk = required.Any(k => k is VK_CONTROL or 0xA2 or 0xA3) || altGr || isDown(VK_CONTROL) == Control;
        var shiftOk = required.Any(k => k is VK_SHIFT or 0xA0 or 0xA1) || isDown(VK_SHIFT) == Shift;
        var altOk = required.Any(k => k is VK_MENU or 0xA4 or 0xA5) || isDown(VK_MENU) == Alt;
        var winOk = (isDown(VK_LWIN) || isDown(VK_RWIN)) == Win;
        return ctrlOk && shiftOk && altOk && winOk;
    }

    /// <summary>Any other key held with this one, which turns a tap into typing.</summary>
    public bool OtherKeyDown(Func<int, bool> isDown)
    {
        var mine = Required.ToHashSet();
        // Generic modifier codes mirror the sided ones.
        if (mine.Overlaps([0xA0, 0xA1])) mine.Add(VK_SHIFT);
        if (mine.Overlaps([0xA2, 0xA3])) mine.Add(VK_CONTROL);
        if (mine.Overlaps([0xA4, 0xA5])) { mine.Add(VK_MENU); mine.Add(VK_CONTROL); mine.Add(0xA2); }
        for (var vk = 0x08; vk <= 0xFE; vk++)
        {
            if (mine.Contains(vk) || vk is 0x01 or 0x02 or 0x04 or 0x05 or 0x06) continue;
            if (isDown(vk)) return true;
        }
        return false;
    }
}
