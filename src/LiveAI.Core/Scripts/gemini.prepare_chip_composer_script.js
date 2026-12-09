() => {
    const editor = [...document.querySelectorAll('div.ql-editor[role="textbox"]')]
        .find(element => element.getClientRects().length);
    if (!editor) return false;
    const chips = editor.querySelectorAll('span.inline-chip, [data-at-mention-chip="true"]');
    if (!chips.length) return false;
    const lastChip = chips[chips.length - 1].closest('span.inline-chip') || chips[chips.length - 1];
    const trimRange = document.createRange();
    trimRange.setStartAfter(lastChip);
    trimRange.setEnd(editor, editor.childNodes.length);
    trimRange.deleteContents();
    const space = document.createTextNode(' ');
    lastChip.parentNode.insertBefore(space, lastChip.nextSibling);
    editor.focus();
    const caret = document.createRange();
    caret.setStartAfter(space);
    caret.collapse(true);
    const selection = window.getSelection();
    if (selection) {
        selection.removeAllRanges();
        selection.addRange(caret);
    }
    return true;
}
