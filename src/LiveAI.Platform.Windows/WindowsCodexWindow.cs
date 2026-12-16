using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using LiveAI.Core.Chat;

namespace LiveAI.Platform.Windows;

/// <summary>Windows UI Automation for the signed-in ChatGPT/Codex Electron window.
/// Invoke controls directly, using Edit → Paste instead of global keystrokes.</summary>
public sealed partial class WindowsCodexWindow : IDesktopChatWindow, IDesktopImageUpload, IDesktopDictationWindow
{
    private IUIAutomation? _automation;
    private readonly Dictionary<string, IUIAutomationElement> _controls = new();
    private Dictionary<string, (string Text, DesktopTextStyle Style)> _styles = [];
    private IUIAutomationElement? _document;
    private nint _window;

    private static nint FindWindow()
    {
        foreach (var name in new[] { "ChatGPT", "Codex" })
        {
            nint result = 0;
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.MainWindowHandle != 0 && process.MainWindowTitle is "ChatGPT" or "Codex")
                        result = process.MainWindowHandle;
                }
            }
            if (result != 0) return result;
        }
        return 0;
    }

    public void Show()
    {
        var hwnd = FindWindow();
        if (hwnd == 0) throw new InvalidOperationException();
        Native.SetForegroundWindow(hwnd);
    }

    public IReadOnlyList<DesktopControl> Read()
    {
        // Electron may replace an accessibility subtree during a streamed response.
        // Retry only the snapshot, never a write or a button click.
        for (int attempt = 0; ; attempt++)
        {
            try { return Snapshot(); }
            catch (COMException) when (attempt < 3) { Thread.Sleep(80); }
        }
    }

    public bool IsCurrent(string document, string editor)
    {
        try
        {
            // Reading live properties also detects a detached editor after navigation.
            return _document?.CurrentName == document && _controls.TryGetValue(editor, out var element)
                && element.CurrentName == element.CachedName;
        }
        catch (COMException) { return false; }
    }

    private IReadOnlyList<DesktopControl> Snapshot()
    {
        _controls.Clear();
        _document = null;
        if (_window == 0 || !Native.IsWindow(_window)) _window = FindWindow();
        if (_window == 0) return [];
        var automation = _automation ??= new CUIAutomation8();
        var root = automation.ElementFromHandle(_window);
        // Batch the cross-process calls. Chromium may need one read to enable accessibility.
        var cache = automation.CreateCacheRequest();
        foreach (var property in new[] { UIA_PropertyIds.UIA_RuntimeIdPropertyId, UIA_PropertyIds.UIA_NamePropertyId,
                     UIA_PropertyIds.UIA_ClassNamePropertyId, UIA_PropertyIds.UIA_IsEnabledPropertyId,
                     UIA_PropertyIds.UIA_AriaRolePropertyId, UIA_PropertyIds.UIA_AriaPropertiesPropertyId })
            cache.AddProperty(property);
        var elements = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, automation.CreateTrueCondition(), cache);
        var result = new List<DesktopControl>();
        var styles = new Dictionary<string, (string Text, DesktopTextStyle Style)>();
        IUIAutomationElement? document = null;
        IUIAutomationTextPattern? text = null;
        bool inThread = false;
        var count = elements.Length;
        for (var i = 0; i < count; i++)
        {
            var element = elements.GetElement(i);
            var role = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) as string;
            if (role == "textbox" && element.CachedClassName?.StartsWith("ProseMirror") == true) role = "composer";
            if (role == "document") { document = element; text = null; }
            if (role == "main") { inThread = true; _document = document; }
            if (role == "composer") inThread = false;
            if (role is not ("button" or "composer" or "main" or "document" or "heading" or "description"
                or "row" or "columnheader" or "gridcell" or "cell"
                or "progressbar" or "menuitem" or "menuitemradio" or "banner" or "list" or "listitem" or "group" or "status")) continue;
            if (element.GetCachedPropertyValue(UIA_PropertyIds.UIA_RuntimeIdPropertyId) is not int[] runtimeId)
                continue;
            var id = string.Join(".", runtimeId);
            bool current = false, collapsed = false;
            if (role is "button" or "composer" or "menuitem" or "menuitemradio")
            {
                _controls[id] = element;
                var aria = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaPropertiesPropertyId) as string;
                collapsed = aria?.Contains("expanded=false") == true;
                current = role == "menuitemradio" ? aria?.Contains("checked=true") == true :
                    aria?.Contains("current=page") == true;
            }
            var name = element.CachedName ?? "";
            if (inThread && role == "button")
            {
                var css = element.CachedClassName ?? "";
                if (css.Contains("group-hover/turn-diff-header:")) role = "changes-card";
                else if (css.Contains("peer/resource-card")) role = "resource-card";
                else if (css.Contains("InlineMentionFocusRing")) role = "mention";
            }
            DesktopTextStyle style = default;
            if (inThread && role == "description" && name.Length > 0 && document != null)
            {
                // Text attributes require cross-process calls. Reuse unchanged runs
                // while polling, and discard entries that left the current document.
                if (_styles.TryGetValue(id, out var previous) && previous.Text == name)
                    styles[id] = previous;
                else
                {
                    try
                    {
                        text ??= document.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) as IUIAutomationTextPattern;
                        if (text?.RangeFromChild(element) is { } range)
                            styles[id] = (name, ReadStyle(range));
                    }
                    catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
                    {
                        // Navigation or streaming can detach a run before RangeFromChild.
                        // Keep its text and retry the optional styling on the next poll.
                    }
                }
                style = styles.GetValueOrDefault(id).Style;
            }
            result.Add(new DesktopControl(id, role, name, element.CachedIsEnabled != 0, current, collapsed, style));
        }
        _styles = styles;
        return result;
    }

    private static DesktopTextStyle ReadStyle(IUIAutomationTextRange range)
    {
        var bold = range.GetAttributeValue(UIA_TextAttributeIds.UIA_FontWeightAttributeId) is int weight && weight >= 600;
        var italic = range.GetAttributeValue(UIA_TextAttributeIds.UIA_IsItalicAttributeId) is true;
        var font = range.GetAttributeValue(UIA_TextAttributeIds.UIA_FontNameAttributeId) as string;
        var code = font is "Consolas" or "Cascadia Code" or "Courier New" ||
            font?.Contains("Mono", StringComparison.OrdinalIgnoreCase) == true;
        // UI Automation reports COLORREF in BGR order.
        int? color = code && range.GetAttributeValue(UIA_TextAttributeIds.UIA_ForegroundColorAttributeId) is int bgr
            ? ((bgr & 255) << 16) | (bgr & 0xff00) | ((bgr >> 16) & 255) : null;
        // Read attributes before extending the range into a different color/font.
        // A preceding newline distinguishes a real break from inline styling.
        var inline = range.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start,
            TextUnit.TextUnit_Character, -1) != 0 && range.GetText(1) is not ("\n" or "\r");
        return new DesktopTextStyle(inline, bold, italic, code, color);
    }

    private IUIAutomationValuePattern Editor(string id) =>
        (IUIAutomationValuePattern)_controls[id].GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId);

    public string Draft(string editorId) => Editor(editorId).CurrentValue;

    public void ClearTranscript(string editorId, string transcript)
    {
        var editor = Editor(editorId);
        if (string.IsNullOrWhiteSpace(transcript) || editor.CurrentValue != transcript) throw new InvalidOperationException();
        KeepFocus(() => editor.SetValue(""));
    }

    public void Invoke(string buttonId)
    {
        var button = _controls[buttonId];
        if (button.CurrentIsEnabled == 0) throw new InvalidOperationException();
        if (button.CurrentIsOffscreen != 0 &&
            button.GetCurrentPattern(UIA_PatternIds.UIA_ScrollItemPatternId) is IUIAutomationScrollItemPattern scroll)
            scroll.ScrollIntoView();
        // Some Codex sidebar entries expose only the legacy default action.
        // Pick one supported pattern before acting. Never repeat a failed invocation.
        if (button.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) is "menuitem" or "menuitemradio" ||
            button.CurrentName.StartsWith("GPT-", StringComparison.OrdinalIgnoreCase) ||
            button.CurrentName is "Send" or "Send message" or "Send prompt" or "发送" or "发送消息"
                or "Dictate" or "听写" or "语音输入" or "Stop dictation" or "停止听写"
                or "Cancel dictation" or "取消听写" or "Starting dictation; click to cancel"
                or "Select ChatGPT model" or "选择 ChatGPT 模型")
            InvokeInBackground(button);
        else if (button.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern invoke)
            invoke.Invoke();
        else InvokeAccessibleControl(button);
    }

    private void InvokeInBackground(IUIAutomationElement control) => KeepFocus(() => InvokeAccessibleControl(control));

    private void KeepFocus(Action action)
    {
        var previous = Native.GetForegroundWindow();
        var renderer = FindWindowEx(_window, 0, "Chrome_RenderWidgetHostHWND", null);
        try { action(); }
        finally
        {
            // Some Electron builds activate on a menu action. Only undo a switch
            // to this very window, never a switch to another application.
            if (previous != 0 && previous != _window && previous != renderer)
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    var active = Native.GetForegroundWindow();
                    if (active == _window || (active != 0 && active == renderer))
                    {
                        if (Native.IsWindow(previous)) Native.SetForegroundWindow(previous);
                        break;
                    }
                    if (active != 0 && active != previous) break;
                    Thread.Sleep(12);
                }
            }
        }
    }

    // Chromium advertises certain expandable chat rows as buttons without UIA
    // Invoke. Find the same accessible button inside this renderer only. Hit
    // testing doesn't move the pointer or send input to a covering window.
    private void InvokeAccessibleControl(IUIAutomationElement button)
    {
        var renderer = FindWindowEx(_window, 0, "Chrome_RenderWidgetHostHWND", null);
        // Some Electron builds expose the accessibility provider directly on
        // the top-level window, without a separate renderer HWND.
        if (renderer == 0) renderer = _window;
        var iid = typeof(IAccessible).GUID;
        const int client = -4;
        if (renderer == 0 || AccessibleObjectFromWindow(renderer, client, ref iid, out var accessible) < 0)
            throw new InvalidOperationException();
        // Chromium may return the previous popup's backdrop on the first hit
        // test. Retry only the lookup, never the default action.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) Thread.Sleep(80);
            if (FindAccessibleControl(accessible, button) is not { } match) continue;
            if (button.CurrentName != button.CachedName || button.CurrentIsEnabled == 0) break;
            match.accDoDefaultAction(0);
            return;
        }
        throw new InvalidOperationException("The desktop button is no longer visible.");
    }

    private static IAccessible? FindAccessibleControl(IAccessible root, IUIAutomationElement button)
    {
        const int pushButton = 43, menuItem = 12, radioButton = 45, menuButton = 57;
        var rect = button.CurrentBoundingRectangle;
        if (rect.right <= rect.left || rect.bottom <= rect.top || button.CurrentIsEnabled == 0) return null;
        var x = (rect.left + rect.right) / 2;
        var y = (rect.top + rect.bottom) / 2;
        var name = button.CachedName;
        var menu = button.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) is "menuitem";
        bool Matches(IAccessible candidate)
        {
            var role = candidate.get_accRole(0);
            if (role is not (pushButton or menuItem or radioButton or menuButton) ||
                (menu && role is not menuItem) || candidate.get_accName(0) != name) return false;
            candidate.accLocation(out var left, out var top, out var width, out var height, 0);
            return Math.Abs(left - rect.left) <= 2 && Math.Abs(top - rect.top) <= 2 &&
                Math.Abs(left + width - rect.right) <= 2 && Math.Abs(top + height - rect.bottom) <= 2;
        }

        // The center may be an icon or the text inside the button.
        var accessible = root;
        for (int i = 0; i < 10 && accessible.accHitTest(x, y) is IAccessible child; i++)
            accessible = child;
        for (int i = 0; i < 6; i++)
        {
            if (Matches(accessible)) return accessible;
            if (accessible.accParent is not IAccessible parent) break;
            accessible = parent;
        }

        // Electron can return a transparent group for the entire client area.
        // Follow overlapping branches inside this renderer to the exact menu item.
        if (!menu || button.CurrentIsOffscreen != 0) return null;
        int budget = 256;
        IAccessible? FindMenuItem(IAccessible parent, int depth)
        {
            if (depth == 0) return null;
            var count = parent.accChildCount;
            for (int i = 1; i <= count && budget-- > 0; i++)
            {
                if (parent.get_accChild(i) is not IAccessible item) continue;
                item.accLocation(out var left, out var top, out var width, out var height, 0);
                if (x < left || x >= left + width || y < top || y >= top + height) continue;
                if (Matches(item)) return item;
                if (FindMenuItem(item, depth - 1) is { } found) return found;
            }
            return null;
        }
        return FindMenuItem(root, 16);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, int objectId, ref Guid iid, out IAccessible result);
}
