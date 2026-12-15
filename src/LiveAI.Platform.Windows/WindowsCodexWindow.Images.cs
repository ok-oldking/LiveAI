namespace LiveAI.Platform.Windows;

public sealed partial class WindowsCodexWindow
{
    // Electron ignores WM_PASTE. Invoke its own menu without global key events.
    // UIA Invoke can activate the window, so use the accessible default action.
    public Task AttachAsync(string editorId, IReadOnlyList<string> files, CancellationToken token) =>
        PasteAsync(editorId, files, null, token);

    public Task SetDraftAsync(string editorId, string text, CancellationToken token) =>
        PasteAsync(editorId, [], text, token);

    private async Task PasteAsync(string editorId, IReadOnlyList<string> files, string? text, CancellationToken token)
    {
        var edit = Read().Single(n => n.Role == "menuitem" && n.Enabled && n.Name is "Edit" or "编辑");
        CheckEditor(editorId, token);
        InvokeInBackground(_controls[edit.Id]);
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(100, token);
            var menu = Read();
            var paste = menu.SingleOrDefault(n => n.Role == "menuitem" && n.Enabled &&
                n.Name is "Paste Ctrl+V" or "粘贴 Ctrl+V" or "Paste" or "粘贴");
            if (paste == null) continue;
            CheckEditor(editorId, token);
            using var clipboard = ClipboardFiles.Copy(files, text);
            CheckEditor(editorId, token);
            if (!clipboard.IsCurrent) throw new InvalidOperationException();
            InvokeInBackground(_controls[paste.Id]);
            // Paste is asynchronous. Keep the files available until the composer
            // reports them, then release the clipboard while uploads finish.
            for (int attempt = 0; attempt < 30; attempt++)
            {
                await Task.Delay(100, token);
                if (!clipboard.IsCurrent) throw new InvalidOperationException();
                var snapshot = Read();
                if (text != null)
                {
                    if (Draft(editorId).ReplaceLineEndings().Trim() == text.ReplaceLineEndings().Trim()) return;
                    continue;
                }
                CheckEditor(editorId, token);
                if (files.All(path => snapshot.Any(n => n.Role == "button" &&
                    n.Name.Contains(Path.GetFileName(path), StringComparison.Ordinal)))) return;
            }
            break;
        }
        throw new TimeoutException();
    }

    private void CheckEditor(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_controls.TryGetValue(id, out var editor) || !string.IsNullOrWhiteSpace(Draft(id)) ||
            editor.CurrentName != editor.CachedName) throw new InvalidOperationException();
    }
}
