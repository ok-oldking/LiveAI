using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using LiveAI.Core.Chat;

namespace LiveAI.Platform.Windows;

/// <summary>Windows UI Automation for the signed-in ChatGPT/Codex Electron window.
/// Invoke controls directly, using Edit → Paste instead of global keystrokes.</summary>
public sealed partial class WindowsCodexWindow : IDesktopChatWindow, IDesktopImageUpload
{
    private IUIAutomation? _automation;
    private readonly Dictionary<string, IUIAutomationElement> _controls = new();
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

    private IReadOnlyList<DesktopControl> Snapshot()
    {
        _controls.Clear();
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
        var count = elements.Length;
        for (var i = 0; i < count; i++)
        {
            var element = elements.GetElement(i);
            var role = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) as string;
            if (role == "textbox" && element.CachedClassName?.StartsWith("ProseMirror") == true) role = "composer";
            if (role is not ("button" or "composer" or "main" or "document" or "heading" or "description"
                or "progressbar" or "menuitem" or "banner" or "list" or "listitem" or "group" or "status")) continue;
            if (element.GetCachedPropertyValue(UIA_PropertyIds.UIA_RuntimeIdPropertyId) is not int[] runtimeId)
                continue;
            var id = string.Join(".", runtimeId);
            bool current = false;
            if (role is "button" or "composer" or "menuitem")
            {
                _controls[id] = element;
                var aria = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaPropertiesPropertyId) as string;
                current = aria?.Contains("current=page") == true;
            }
            result.Add(new DesktopControl(id, role, element.CachedName ?? "", element.CachedIsEnabled != 0, current));
        }
        return result;
    }

    private IUIAutomationValuePattern Editor(string id) =>
        (IUIAutomationValuePattern)_controls[id].GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId);

    public string Draft(string editorId) => Editor(editorId).CurrentValue;

    public void Invoke(string buttonId)
    {
        var button = _controls[buttonId];
        if (button.CurrentIsEnabled == 0) throw new InvalidOperationException();
        // Some Codex sidebar entries expose only the legacy default action.
        // Pick one supported pattern before acting. Never repeat a failed invocation.
        if (button.CurrentName is "Send" or "Send message" or "Send prompt" or "发送" or "发送消息")
            InvokeInBackground(button);
        else if (button.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern invoke)
            invoke.Invoke();
        else InvokeAccessibleControl(button);
    }

    private void InvokeInBackground(IUIAutomationElement control)
    {
        var previous = Native.GetForegroundWindow();
        var renderer = FindWindowEx(_window, 0, "Chrome_RenderWidgetHostHWND", null);
        try { InvokeAccessibleControl(control); }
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
        var iid = typeof(IAccessible).GUID;
        const int client = -4, pushButton = 43, menuItem = 12;
        if (renderer == 0 || AccessibleObjectFromWindow(renderer, client, ref iid, out var accessible) < 0)
            throw new InvalidOperationException();
        var rect = button.CurrentBoundingRectangle;
        var x = (rect.left + rect.right) / 2;
        var y = (rect.top + rect.bottom) / 2;
        // The center may be an icon or the text inside the button.
        for (int i = 0; i < 10 && accessible.accHitTest(x, y) is IAccessible child; i++)
            accessible = child;
        for (int i = 0; i < 6; i++)
        {
            if (accessible.get_accRole(0) is pushButton or menuItem && accessible.get_accName(0) == button.CurrentName)
            {
                accessible.accLocation(out var left, out var top, out var width, out var height, 0);
                if (Math.Abs(left - rect.left) > 2 || Math.Abs(top - rect.top) > 2 ||
                    Math.Abs(left + width - rect.right) > 2 || Math.Abs(top + height - rect.bottom) > 2) break;
                accessible.accDoDefaultAction(0);
                return;
            }
            if (accessible.accParent is not IAccessible parent) break;
            accessible = parent;
        }
        throw new InvalidOperationException("The desktop button is no longer visible.");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, int objectId, ref Guid iid, out IAccessible result);
}
