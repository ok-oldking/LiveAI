async ({site, full}) => {
    const readContent = __READ_CONTENT__;
    const gemini = site === 'gemini';
    const users = gemini ? 'user-query'
        : '[data-chatgpt-search-unit-key$=":user"], [data-message-author-role="user"], [data-turn="user"]';
    const assistants = gemini ? 'model-response'
        : '[data-chatgpt-assistant-response], [data-message-author-role="assistant"], [data-turn="assistant"]';
    const units = users + ', ' + assistants;
    const messages = [];
    for (const unit of document.querySelectorAll(units)) {
        if (unit.parentElement?.closest(units)) continue;
        if (unit.matches(users)) {
            const bubble = gemini ? unit.querySelector('.query-text, [data-test-id="user-query-text"]')
                : unit.querySelector('.whitespace-pre-wrap') || unit.querySelector('[data-message-author-role="user"]');
            const content = bubble || unit;
            const lines = content.querySelectorAll('.query-text-line');
            const text = (lines.length ? [...lines].map(line => line.textContent).join('\n')
                : content.innerText || content.textContent || '').trim();
            if (text) messages.push({role: 'user', text});
        } else {
            const bodies = unit.querySelectorAll('.markdown, .prose, [data-markdown-text-style="assistant-message"], [data-response-body]');
            const body = [...bodies].find(el => !el.closest('[class~="group/activity-header"], [class~="group/agent-activity"], [data-markdown-text-tone="tertiary"]')) || unit;
            let text = (body.innerText || '').trim(), html = '';
            if (full) {
                const rendered = await readContent(body);
                text = rendered.text || text;
                html = rendered.html || '';
            }
            if (text || html) messages.push({role: 'assistant', text, html});
        }
    }
    return messages;
}
