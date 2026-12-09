async () => {
    // Every message of the open conversation, oldest first. Replies go through the same
    // reader as live replies (put in below by the app), so they render alike.
    const readContent = __READ_CONTENT__;
    const userSelector = '[data-chatgpt-search-unit-key$=":user"], [data-message-author-role="user"]';
    const assistantSelector = '[data-chatgpt-assistant-response], [data-message-author-role="assistant"]';
    const thinking = '[class~="group/activity-header"], [class~="group/agent-activity"], [data-markdown-text-tone="tertiary"]';
    const bodySelector = '.markdown, .prose, [data-markdown-text-style="assistant-message"], [data-response-body]';
    const messages = [];
    for (const unit of document.querySelectorAll(`${userSelector}, ${assistantSelector}`)) {
        if (unit.parentElement && unit.parentElement.closest(`${userSelector}, ${assistantSelector}`)) continue;
        if (unit.matches(userSelector)) {
            const bubble = unit.querySelector('.whitespace-pre-wrap') || unit;
            const text = (bubble.innerText || bubble.textContent || '').trim();
            const images = [...unit.querySelectorAll('img')].filter(image => (image.naturalWidth || image.width) >= 32).length;
            if (text || images) messages.push({role: 'user', text, html: '', images});
            continue;
        }
        const bodies = [...unit.querySelectorAll(bodySelector)].filter(body => !body.closest(thinking));
        // The outermost body holds the whole reply; nested matches are parts of it.
        const body = bodies.find(candidate => !bodies.some(other => other !== candidate && other.contains(candidate))) || unit;
        try {
            const content = await readContent(body);
            if ((content.text || '').trim() || (content.html || '').includes('<img ')) {
                messages.push({role: 'assistant', text: content.text || '', html: content.html || '', images: 0});
            }
        } catch (_) {
            const text = (unit.innerText || '').trim();
            if (text) messages.push({role: 'assistant', text, html: '', images: 0});
        }
    }
    return messages;
}
