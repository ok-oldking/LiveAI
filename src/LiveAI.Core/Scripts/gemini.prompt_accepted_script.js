userQueriesBefore => {
    if (typeof userQueriesBefore === 'number'
        && document.querySelectorAll('user-query').length > userQueriesBefore) {
        return true;
    }
    const editor = [...document.querySelectorAll('div.ql-editor[role="textbox"]')]
        .find(element => element.getClientRects().length);
    if (!editor) return false;
    const text = (editor.innerText || '').replace(/[\u200b\ufeff]/g, '').trim();
    const hasChip = Boolean(editor.querySelector('span.inline-chip, [data-at-mention-chip="true"]'));
    const hasAttachment = Boolean(document.querySelector('uploader-file-preview'));
    return !text && !hasChip && !hasAttachment;
}
