payload => {
    const editor = [...document.querySelectorAll('div.ql-editor[role="textbox"]')]
        .find(element => element.getClientRects().length);
    if (!editor) return false;
    const binary = atob(payload.data);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    const file = new File([bytes], payload.name, {type: payload.mimeType});
    const dataTransfer = new DataTransfer();
    dataTransfer.items.add(file);
    editor.focus();
    const event = new ClipboardEvent('paste', {
        bubbles: true,
        cancelable: true,
        clipboardData: dataTransfer,
    });
    editor.dispatchEvent(event);
    return true;
}
