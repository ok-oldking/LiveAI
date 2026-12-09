using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Controls;

/// <summary>
/// Click, then press a key or combination to record a shortcut. A modifier pressed and
/// released alone ("Right Alt") is a valid shortcut too, so games keep their other keys.
/// </summary>
public sealed class HotkeyBox : Button
{
    public static readonly StyledProperty<string> KeyNameProperty =
        AvaloniaProperty.Register<HotkeyBox, string>(nameof(KeyName), "", defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private bool _recording;
    private string? _heldModifier;
    private readonly HashSet<string> _modifiers = [];

    public HotkeyBox()
    {
        MinWidth = 170;
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        UpdateContent();
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public string KeyName { get => GetValue(KeyNameProperty); set => SetValue(KeyNameProperty, value); }

    /// <summary>Raised when recording starts (true) and ends (false), so global shortcuts can pause.</summary>
    public event Action<bool>? RecordingChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KeyNameProperty) UpdateContent();
    }

    protected override void OnClick()
    {
        base.OnClick();
        SetRecording(!_recording);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        SetRecording(false);
    }

    private void SetRecording(bool recording)
    {
        if (_recording == recording) return;
        _recording = recording;
        _heldModifier = null;
        _modifiers.Clear();
        Classes.Set("recording", recording);
        UpdateContent();
        RecordingChanged?.Invoke(recording);
    }

    private void UpdateContent() =>
        Content = _recording ? T("Press a key…") : string.IsNullOrEmpty(KeyName) ? T("Not set") : KeyName;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!_recording) { base.OnKeyDown(e); return; }
        e.Handled = true;
        if (e.Key == Key.Escape) { SetRecording(false); return; }
        if (ModifierName(e) is { } modifier)
        {
            _modifiers.Add(modifier);
            _heldModifier = _modifiers.Count == 1 ? modifier : null;
            return;
        }
        var key = NameOf(e.Key);
        if (key is null) return;
        var parts = new List<string>();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(key);
        Commit(string.Join("+", parts));
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (!_recording) { base.OnKeyUp(e); return; }
        e.Handled = true;
        // A lone modifier released without another key is the shortcut itself.
        if (ModifierName(e) is { } modifier && modifier == _heldModifier) Commit(modifier);
        else if (ModifierName(e) is { } other) _modifiers.Remove(other);
    }

    private void Commit(string name)
    {
        KeyName = name;
        SetRecording(false);
    }

    private static string? ModifierName(KeyEventArgs e) => e.PhysicalKey switch
    {
        PhysicalKey.AltLeft => "Left Alt",
        PhysicalKey.AltRight => "Right Alt",
        PhysicalKey.ControlLeft => "Left Ctrl",
        PhysicalKey.ControlRight => "Right Ctrl",
        PhysicalKey.ShiftLeft => "Left Shift",
        PhysicalKey.ShiftRight => "Right Shift",
        _ => e.Key switch
        {
            Key.LeftAlt => "Left Alt", Key.RightAlt => "Right Alt",
            Key.LeftCtrl => "Left Ctrl", Key.RightCtrl => "Right Ctrl",
            Key.LeftShift => "Left Shift", Key.RightShift => "Right Shift",
            _ => null,
        },
    };

    private static string? NameOf(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        >= Key.F1 and <= Key.F24 => key.ToString(),
        Key.Space => "Space", Key.Tab => "Tab", Key.Back => "Backspace", Key.Enter => "Enter",
        Key.Insert => "Insert", Key.Delete => "Delete", Key.Home => "Home", Key.End => "End",
        Key.PageUp => "PageUp", Key.PageDown => "PageDown", Key.Pause => "Pause", Key.CapsLock => "CapsLock",
        Key.Left => "Left", Key.Right => "Right", Key.Up => "Up", Key.Down => "Down",
        Key.OemTilde => "`", Key.OemMinus => "-", Key.OemPlus => "=", Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]", Key.OemPipe => "\\", Key.OemSemicolon => ";", Key.OemQuotes => "'",
        Key.OemComma => ",", Key.OemPeriod => ".", Key.OemQuestion => "/",
        _ => null,
    };
}
