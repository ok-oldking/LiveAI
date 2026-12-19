using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Configuration;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed partial class PromptEditor(ChatPrompt prompt, Action<PromptEditor> save) : ObservableObject
{
    public string Id => prompt.Id;
    public bool IsReadOnly => prompt.IsReadOnly;
    public bool IsDefault => prompt.IsDefault;
    public bool IsNone => prompt.IsNone;
    public bool IsIncomplete => !IsReadOnly && (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Text));

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIncomplete))] private string _name = prompt.Name;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIncomplete))] private string _text = prompt.Text;

    partial void OnNameChanged(string value) => save(this);
    partial void OnTextChanged(string value) => save(this);
}

public sealed partial class SettingsViewModel
{
    [ObservableProperty] private IReadOnlyList<PromptEditor> _promptChoices = [];
    [ObservableProperty] private PromptEditor? _selectedPrompt;

    private ChatPrompts Prompts => S.Prompts[Instance.Language];

    private void LoadPrompts()
    {
        var loading = _loading;
        _loading = true;
        PromptChoices = Prompts.Choices.Select(p => new PromptEditor(p, SavePrompt)).ToList();
        SelectedPrompt = PromptChoices.First(p => p.Id == Prompts.SelectedId);
        _loading = loading;
    }

    private void SyncPromptSelection()
    {
        if (SelectedPrompt?.Id == Prompts.SelectedId) return;
        if (PromptChoices.FirstOrDefault(p => p.Id == Prompts.SelectedId) is { } selected)
            SelectedPrompt = selected;
    }

    partial void OnSelectedPromptChanged(PromptEditor? value)
    {
        if (value is not null && value.Id != Prompts.SelectedId) Save(_ => Prompts.SelectedId = value.Id);
    }

    private void SavePrompt(PromptEditor editor)
    {
        if (editor != SelectedPrompt || editor.IsReadOnly || editor.IsIncomplete) return;
        Save(_ => Prompts.EditSelected(editor.Name, editor.Text));
    }

    [RelayCommand]
    private void AddPrompt()
    {
        var number = 1;
        while (Prompts.Items.Any(p => p.Name == T("My prompt {0}", number))) number++;
        Save(_ => Prompts.Add(T("My prompt {0}", number), Prompts.Selected.IsNone ? Prompts.Items[0].Text : Prompts.Selected.Text));
        LoadPrompts();
    }

    [RelayCommand]
    private void DeletePrompt()
    {
        Save(_ => Prompts.DeleteSelected());
        LoadPrompts();
    }
}
