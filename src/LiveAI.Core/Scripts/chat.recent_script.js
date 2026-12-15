site => {
    const gemini = site === 'gemini';
    const anchors = gemini
        ? 'conversations-list a[href], bard-sidenav a[href], side-navigation-content a[href], a[data-test-id="conversation"]'
        : 'nav a[href], aside a[href], [data-testid="history-sidebar"] a[href]';
    const path = gemini ? /^(?:\/u\/\d+)?\/app\/[a-zA-Z0-9_-]+\/?$/ : /^\/c\/[a-zA-Z0-9_-]+\/?$/;
    const chats = [];
    const seen = new Set();
    for (const link of document.querySelectorAll(anchors)) {
        if (link.origin !== location.origin || !path.test(link.pathname)) continue;
        const url = link.origin + link.pathname.replace(/\/$/, '');
        if (seen.has(url)) continue;
        seen.add(url);
        const label = link.querySelector('.conversation-title, [dir="auto"]') || link;
        const title = (label.textContent || link.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
        chats.push({title: title || link.pathname, url});
        if (chats.length === 12) break;
    }
    return chats;
}
