userMessagesBefore => {
    if (typeof userMessagesBefore === 'number' && document.querySelectorAll(
        '[data-message-author-role="user"]').length > userMessagesBefore) return true;
    const composer = [...document.querySelectorAll(
        '[data-composer-markdown], #prompt-textarea, textarea[name="prompt-textarea"], '
        + '[data-composer-surface="true"] [contenteditable="true"][role="textbox"]'
    )].find(element => element.getClientRects().length);
    if (!composer) return false;
    const text = composer.value ?? composer.innerText ?? '';
    const attachments = composer.closest('form')?.querySelector(
        '[data-composer-attachments] [class*="group/composer-attachment"]'
    );
    // A failed upload keeps the prompt; stop waiting so send() can retry it.
    if (attachments && /upload failed|failed to upload|上传失败|上傳失敗/i.test(
        composer.closest('form').querySelector('[data-composer-attachments]').textContent || ''
    )) return 'failed';
    return !text.trim() && !attachments;
}
