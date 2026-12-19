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
    private readonly Flyout _projectMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterClasses = { "projects" } };
    private readonly TextBox _search = new() { MinHeight = 32, FontSize = 13 };
    private readonly ListBox _projects = new() { MaxHeight = 306, Background = Brushes.Transparent };
    private readonly TextBlock _projectStatus = new() { FontSize = 12, Margin = new Thickness(8, 4), Opacity = .75, TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<ChatProject> _choices = [];
    private IReadOnlyList<ChatProject> _visibleProjects = [];
    private ChatProject? _renderedSelection;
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
        _projectMenu.FlyoutPresenterClasses.Set("codex", _vm.IsLocalChat);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(_vm.IsLocalChat)) return;
            _projectMenu.FlyoutPresenterClasses.Set("codex", _vm.IsLocalChat);
            _choices = [];
        };
        _projectMenu.Content = new StackPanel
        {
            Width = 316, Spacing = 6, Children = { _search, _projects, _projectStatus }
        };
        _projectMenu.Opening += (_, _) =>
        {
            _choices = _vm.CachedProjects;
            _loadStatus = _vm.Session == null ? "Wait for the chat to be ready" :
                _choices.Count == 0 ? "Loading projects…" : "";
            _search.PlaceholderText = T("Search projects");
            _search.Text = "";
            _projects.SelectedIndex = -1;
            FilterProjects();
            _vm.RefreshProjects();
        };
        _projectMenu.Opened += (_, _) => Dispatcher.UIThread.Post(() => _search.Focus(), DispatcherPriority.Input);
        _vm.ProjectsLoaded += (projects, status) =>
        {
            if (status == _loadStatus && _choices.SequenceEqual(projects)) return;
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
        _vm.SwitchProject(project.Id == "" ? null : project);
        _projectMenu.Hide();
    }

    private void FilterProjects()
    {
        var query = _search.Text?.Trim() ?? "";
        var visible = _choices.Prepend(new ChatProject("", T("None"), "")).Where(p => p.Matches(query)).ToList();
        // Reopening the picker and clearing search can both trigger this for the same rows.
        if (_renderedSelection != _vm.SelectedProject || !_visibleProjects.SequenceEqual(visible))
        {
            _renderedSelection = _vm.SelectedProject;
            _visibleProjects = visible;
            _projects.ItemsSource = visible.Select(CreateProjectItem).ToList();
        }
        _projectStatus.IsVisible = _loadStatus.Length > 0 || visible.Count == 0;
        _projectStatus.Text = _loadStatus.Length > 0 ? T(_loadStatus) : T("No matching projects");
    }

    private ListBoxItem CreateProjectItem(ChatProject project)
    {
        var current = _vm.SelectedProject;
        var active = current == null ? project.Id == "" : current == project;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("14,*,Auto,14"), ColumnSpacing = 8 };
        var icon = new PathIcon { Data = ProjectIcon.Data, Width = 13, Height = 13, IsVisible = project.Id != "" };
        var check = new TextBlock { Text = active ? "✓" : "", Foreground = ProjectIcon.Foreground };
        var name = new TextBlock { Text = project.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, MaxLines = 1 };
        var source = new TextBlock { Text = project.Source, FontSize = 11, Opacity = .72, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(source, 2);
        Grid.SetColumn(check, 3);
        row.Children.Add(icon);
        row.Children.Add(check);
        row.Children.Add(name);
        row.Children.Add(source);
        var item = new ListBoxItem { Content = row, Tag = project, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        item.Classes.Set("current", active);
        item.Tapped += (_, _) => { _projects.SelectedItem = item; ChooseProject(); };
        ToolTip.SetTip(item, _vm.IsLocalChat && Path.IsPathFullyQualified(project.Id) ? project.Id : project.Name);
        return item;
    }
}
