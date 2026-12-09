using Avalonia.Controls;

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
    }
}
