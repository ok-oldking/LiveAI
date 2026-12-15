using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.Views;

public partial class OverlayWindow
{
    private readonly MenuFlyout _promptMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly Flyout _projectMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly TextBox _search = new() { MinHeight = 32, FontSize = 13 };
    private readonly ListBox _projects = new() { MaxHeight = 260, Background = Brushes.Transparent };
    private readonly TextBlock _projectStatus = new() { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<ChatProject> _choices = [];
    private string _loadStatus = "";

    private void WirePickers()
    {
        // Avalonia creates the presenter before Opening. Bind its collection up front.
        var promptItems = new ObservableCollection<MenuItem>();
        _promptMenu.ItemsSource = promptItems;
        PromptButton.Flyout = _promptMenu;
        _promptMenu.Opening += (_, _) =>
        {
            promptItems.Clear();
            foreach (var prompt in _vm.PromptChoices)
            {
                var item = new MenuItem
                {
                    Header = new TextBlock { Text = prompt.Label, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis },
                    ToggleType = MenuItemToggleType.Radio, IsChecked = _vm.SelectedPrompt == prompt
                };
                item.Click += (_, _) => _vm.SelectedPrompt = prompt;
                promptItems.Add(item);
            }
        };

        ProjectButton.Flyout = _projectMenu;
        _projectMenu.Content = new StackPanel
        {
            Width = 300, Spacing = 6, Children = { _search, _projects, _projectStatus }
        };
        _projectMenu.Opening += (_, _) =>
        {
            _choices = [];
            _loadStatus = _vm.Session == null ? "Wait for the chat to be ready" : "Loading projects…";
            _search.PlaceholderText = T("Search projects");
            _search.Text = "";
            FilterProjects();
            _vm.RefreshProjects();
        };
        _projectMenu.Opened += (_, _) => Dispatcher.UIThread.Post(() => _search.Focus(), DispatcherPriority.Input);
        _vm.ProjectsLoaded += (projects, status) =>
        {
            _choices = projects;
            _loadStatus = status;
            if (_projectMenu.IsOpen) FilterProjects();
        };
        _search.TextChanged += (_, _) => FilterProjects();
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && _projects.ItemCount > 0)
            {
                _projects.SelectedIndex = 0;
                _projects.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && _projects.ItemCount > 0)
            {
                _projects.SelectedIndex = 0;
                ChooseProject();
                e.Handled = true;
            }
        };
        _projects.Tapped += (_, _) => ChooseProject();
        _projects.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ChooseProject();
            e.Handled = true;
        };
    }

    private void ChooseProject()
    {
        if (_projects.SelectedItem is not ListBoxItem { Tag: ChatProject project }) return;
        _vm.SelectedProject = project.Id == "" ? null : project;
        _projectMenu.Hide();
    }

    private void FilterProjects()
    {
        var query = _search.Text?.Trim() ?? "";
        _projects.Items.Clear();
        foreach (var project in _choices.Prepend(new ChatProject("", T("None"), "")).Where(p => p.Matches(query)))
        {
            var current = _vm.SelectedProject;
            var active = current == null ? project.Id == "" : current == project;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
            var check = new TextBlock { Text = active ? "✓" : "", Width = 14, Foreground = Brush.Parse("#4CC9F0") };
            var name = new TextBlock { Text = project.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 };
            var source = new TextBlock { Text = project.Source, FontSize = 11, Opacity = .72, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(source, 2);
            row.Children.Add(check);
            row.Children.Add(name);
            row.Children.Add(source);
            var item = new ListBoxItem { Content = row, Tag = project, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            ToolTip.SetTip(item, project.Name);
            _projects.Items.Add(item);
        }
        _projectStatus.Text = _loadStatus.Length > 0 ? T(_loadStatus)
            : _projects.ItemCount == 0 ? T("No matching projects") : T("Filters conversations and sets the project for new chats.");
    }
}
