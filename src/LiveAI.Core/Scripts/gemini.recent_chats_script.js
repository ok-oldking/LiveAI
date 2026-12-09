limit => {
    const chats = [];
    const seen = new Set();
    const selectors = [
        '[data-test-id="conversation"] a[href]',
        'conversations-list a[href]',
        'bard-sidenav a[href]',
        'side-navigation-content a[href]',
    ];
    for (const selector of selectors) {
        for (const anchor of document.querySelectorAll(selector)) {
            if (chats.length >= limit) return chats;
            let parsed;
            try {
                parsed = location.origin && location.origin !== 'null'
                    ? new URL(anchor.href, location.origin)
                    : new URL(anchor.href);
            } catch (_) { continue; }
            const path = parsed.pathname.replace(/\/+$/, '');
            if (!/^(?:\/u\/\d+)?\/app\/[0-9A-Za-z_-]+$/.test(path)) continue;
            const url = parsed.origin + path;
            if (seen.has(url)) continue;
            seen.add(url);
            const rawTitle = anchor.getAttribute('aria-label') || anchor.textContent || '';
            const title = String(rawTitle).replace(/\s+/g, ' ').trim();
            chats.push({title: title || url, url});
        }
        if (chats.length) break;
    }
    return chats;
}
