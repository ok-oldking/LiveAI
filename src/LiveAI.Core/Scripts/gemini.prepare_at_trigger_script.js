() => {
    const editor = [...document.querySelectorAll('div.ql-editor[role="textbox"]')]
        .find(element => element.getClientRects().length);
    if (!editor) return null;
    const raw = editor.innerText || '';
    const trimmed = raw.replace(/[\u200b\ufeff]/g, '');
    const needsSpace = trimmed.trim().length > 0 && !/\s$/.test(trimmed);
    editor.focus();
    const range = document.createRange();
    range.selectNodeContents(editor);
    range.collapse(false);
    const selection = window.getSelection();
    if (selection) {
        selection.removeAllRanges();
        selection.addRange(range);
    }
    return needsSpace ? ' @' : '@';
}
