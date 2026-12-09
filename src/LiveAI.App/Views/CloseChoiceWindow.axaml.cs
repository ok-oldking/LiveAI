using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace LiveAI.App.Views;

/// <summary>What the overlay's close button does: "hide" or "quit"; null when cancelled.</summary>
public sealed record CloseChoice(string Action, bool Remember);

/// <summary>Asks whether the close button hides LiveAI to the tray or quits it.</summary>
public partial class CloseChoiceWindow : Window
{
    public CloseChoiceWindow()
    {
        InitializeComponent();
        HideButton.Click += (_, _) => Close(new CloseChoice("hide", Remember.IsChecked == true));
        QuitButton.Click += (_, _) => Close(new CloseChoice("quit", Remember.IsChecked == true));
        CancelButton.Click += (_, _) => Close(null);
        CloseButton.Click += (_, _) => Close(null);
        // No title bar: drag the card to move it.
        Card.PointerPressed += (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null
                && source.FindAncestorOfType<CheckBox>(includeSelf: true) is null)
                BeginMoveDrag(e);
        };
    }
}
