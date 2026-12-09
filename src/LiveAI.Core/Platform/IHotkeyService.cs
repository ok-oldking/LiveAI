namespace LiveAI.Core.Platform;

public enum HotkeyAction
{
    /// <summary>Hold to dictate; release sends with a screenshot.</summary>
    HoldWithScreenshot,
    /// <summary>Hold to dictate; release sends text only.</summary>
    HoldWithoutScreenshot,
    /// <summary>Press to attach a screenshot to the next prompt.</summary>
    AddScreenshot,
}

/// <summary>System-wide keys that work while a game or another app has focus.</summary>
public interface IHotkeyService : IDisposable
{
    /// <summary>Raised on a background thread when a bound key goes down.</summary>
    event Action<HotkeyAction>? Pressed;
    /// <summary>Raised on a background thread when a bound key is released.</summary>
    event Action<HotkeyAction>? Released;

    /// <summary>Key names such as "Right Alt", "F8" or "Ctrl+Shift+Space"; empty disables an action.</summary>
    void SetBindings(IReadOnlyDictionary<HotkeyAction, string> bindings);
    bool IsValidKey(string keyName);
    void Start();
    void Stop();
}
