using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

public sealed partial class DesktopChatBackend
{
    private const string OpenInDesktop = "Open the selected chat in Codex Desktop and reconnect to use this control.";
    private const string NoModels = "Could not read the model menu in Codex Desktop.";
    private string? _sendModel;
    private ModelPickerState _models = ModelPickerState.Empty;
    public ModelPickerState Models => _models;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;

    private void PublishCurrentModel(DesktopChatPage? page)
    {
        _sendModel = null;
        _models = new ModelPickerState([], page?.ModelLabel ?? _selected?.Model ?? "");
        ModelStateChanged?.Invoke(_sessionId!, _models);
    }

    // The desktop model menu and microphone operate on the visible composer.
    // A background MCP selection must never change another chat's settings.
    private async Task<DesktopChatPage> VisibleChatAsync(string session, CancellationToken token)
    {
        if (session != _sessionId) throw new ChatError(Changed);
        if (_target == null && _selected != null)
        {
            var history = await ReadToolAsync(_selected, token, 1);
            if (Read() is not { } visible || IdentifyVisible(visible)?.Key != _selected.Key ||
                !MatchesHistory(visible, _selected, history)) throw new ChatError(OpenInDesktop);
            _target = visible;
        }
        if (_target == null) throw new ChatError(OpenInDesktop);
        var page = Current(session);
        if (page.NeedsInput) throw new ChatError(NeedsInput);
        return page;
    }

    public void RequestModelOptions(string sessionId) => ModelMenu(sessionId, null);
    public void RequestSelectModel(string sessionId, string modelId, string thinkingId) => ModelMenu(sessionId, modelId);

    private void ModelMenu(string sessionId, string? choice) => _queue.Writer.TryWrite(async () =>
    {
        try
        {
            var token = _shutdown.Token;
            if (_sessionId != sessionId) throw new ChatError(Changed);
            if (_selected is { Kind: "codex" } && _target == null)
            {
                var supported = await _tools!.ListModelsAsync(token);
                if (supported.Count > 0)
                {
                    if (choice != null)
                    {
                        if (!supported.Contains(choice)) throw new ChatError(NoModels);
                        _sendModel = choice;
                    }
                    _models = new ModelPickerState(supported.Select(id => new ModelOption(id, id)).ToList(), _sendModel ?? _selected.Model);
                    ModelStateChanged?.Invoke(sessionId, _models);
                    if (choice != null) ModelSelected?.Invoke(true, "");
                    return;
                }
            }
            var page = await VisibleChatAsync(sessionId, token);
            var trigger = page.ModelButton ?? throw new ChatError(NoModels);
            if (choice != null && !_models.Models.Any(m => m.Id == choice)) throw new ChatError(NoModels);
            if (choice != null && page.Stop != null) throw new ChatError(Busy);
            window.Invoke(trigger.Id);
            var opened = true;
            var nested = false;
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(100, token);
                    var tree = window.Read();
                    var current = DesktopChatPage.Parse(tree);
                    if (current?.Editor != page.Editor || current.Title != page.Title || current.Mode != page.Mode)
                        throw new ChatError(Changed);
                    var menu = tree.SkipWhile(n => n.Id != trigger.Id).ToList();
                    // Codex nests models under Select model. ChatGPT lists them directly.
                    if (!nested && menu.FirstOrDefault(n => n.Role == "menuitem" && n.Enabled &&
                        n.Name is "Select model" or "选择模型") is { } select)
                    {
                        window.Invoke(select.Id);
                        nested = true;
                        continue;
                    }
                    var options = menu.Where(n => n.Role == "menuitemradio" && n.Enabled && n.Name.Length > 0).ToList();
                    if (options.Count == 0) continue;
                    var selected = options.FirstOrDefault(n => n.Current)?.Name ?? page.ModelLabel;
                    if (choice != null && choice != selected)
                    {
                        var item = options.SingleOrDefault(n => n.Name == choice) ?? throw new ChatError(NoModels);
                        window.Invoke(item.Id);
                        opened = false;
                        for (int attempt = 0; attempt < 15; attempt++)
                        {
                            await Task.Delay(120, token);
                            var after = Current(sessionId);
                            if (after.ModelLabel.Length == 0 || (after.ModelLabel == page.ModelLabel &&
                                choice != after.ModelLabel && !choice.StartsWith(after.ModelLabel + " ", StringComparison.Ordinal))) continue;
                            selected = choice;
                            break;
                        }
                        if (selected != choice) throw new ChatError(NoModels);
                    }
                    if (choice != null && _selected is { Kind: "codex" })
                        _sendModel = choice.StartsWith("GPT-", StringComparison.OrdinalIgnoreCase)
                            ? choice.Replace(' ', '-').ToLowerInvariant() : null;
                    _models = new ModelPickerState(options.Select(n => new ModelOption(n.Name, n.Name)).ToList(), selected);
                    ModelStateChanged?.Invoke(sessionId, _models);
                    if (choice != null) ModelSelected?.Invoke(true, "");
                    return;
                }
                throw new ChatError(NoModels);
            }
            finally
            {
                if (opened)
                {
                    try
                    {
                        var tree = window.Read();
                        if (tree.SkipWhile(n => n.Id != trigger.Id).Any(n => n.Role == "menuitemradio" ||
                            n.Role == "menuitem" && n.Name is "Select model" or "选择模型"))
                            window.Invoke(trigger.Id);
                    }
                    catch (Exception error)
                    {
                        // A failed dismissal must not turn a published result into a second, failed result.
                        Log.Warning($"Could not close the desktop model menu ({error.GetType().Name}).");
                    }
                }
            }
        }
        catch (Exception error)
        {
            ModelSelected?.Invoke(false, error is ChatError ? error.Message : NoModels);
        }
    });
}
