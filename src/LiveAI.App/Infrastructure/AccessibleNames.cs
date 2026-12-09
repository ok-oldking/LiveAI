using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace LiveAI.App.Infrastructure;

/// <summary>
/// Icon-only buttons carry their meaning in a tooltip; screen readers and UI automation need
/// it as the accessible name too.
/// </summary>
public static class AccessibleNames
{
    public static void FromToolTips(Visual root)
    {
        foreach (var control in root.GetVisualDescendants().OfType<Control>().Prepend(root as Control))
        {
            if (control is not (Button or ToggleButton or ComboBox)) continue;
            // Buttons that show text already have that text as their name.
            if (control is not ComboBox && control.GetVisualDescendants().OfType<TextBlock>().Any(t => !string.IsNullOrEmpty(t.Text))) continue;
            if (ToolTip.GetTip(control) is string tip && tip.Length > 0) AutomationProperties.SetName(control, tip);
        }
    }
}
