async () => {
    // Every message of the open conversation, oldest first. Replies go through the same
    // reader as live replies (put in below by the app), so they render alike.
    const readContent = __READ_CONTENT__;
    const userSelector = '[data-chatgpt-search-unit-key$=":user"], [data-message-author-role="user"]';
    const assistantSelector = '[data-chatgpt-assistant-response], [data-message-author-role="assistant"]';
    const thinking = '[class~="group/activity-header"], [class~="group/agent-activity"], [data-markdown-text-tone="tertiary"]';
    const bodySelector = '.markdown, .prose, [data-markdown-text-style="assistant-message"], [data-response-body]';
    const messages = [];
    // A copy of a sent picture, as a data URL, at most 1920 pixels across like the upload.
    // The canvas is tainted when the image comes from another origin, so then the file is
    // fetched with the page's sign-in.
    const thumbnail = async image => {
        const draw = (source, width, height) => {
            const scale = Math.min(1, 1920 / Math.max(width, height));
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(width * scale));
            canvas.height = Math.max(1, Math.round(height * scale));
            canvas.getContext('2d').drawImage(source, 0, 0, canvas.width, canvas.height);
            return canvas.toDataURL('image/jpeg', 0.92);
        };
        try {
            if (image.complete && image.naturalWidth) return draw(image, image.naturalWidth, image.naturalHeight);
        } catch (_) {}
        try {
            const response = await fetch(image.currentSrc || image.src, {credentials: 'include'});
            if (response.ok) {
                const bitmap = await createImageBitmap(await response.blob());
                return draw(bitmap, bitmap.width, bitmap.height);
            }
        } catch (_) {}
        return null;
    };
    for (const unit of document.querySelectorAll(`${userSelector}, ${assistantSelector}`)) {
        if (unit.parentElement && unit.parentElement.closest(`${userSelector}, ${assistantSelector}`)) continue;
        if (unit.matches(userSelector)) {
            const bubble = unit.querySelector('.whitespace-pre-wrap') || unit;
            const text = (bubble.innerText || bubble.textContent || '').trim();
            const shown = [...unit.querySelectorAll('img')].filter(image => (image.naturalWidth || image.width) >= 32);
            const pictures = [];
            for (const image of shown.slice(0, 8)) {
                const picture = await thumbnail(image);
                if (picture) pictures.push(picture);
            }
            if (text || shown.length) messages.push({role: 'user', text, html: '', images: shown.length, pictures});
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
