site => {
    const gemini = site === 'gemini';
    const anchors = gemini
        ? 'conversations-list a[href], bard-sidenav a[href], side-navigation-content a[href], a[data-test-id="conversation"]'
        : 'nav a[href], aside a[href], [data-testid="history-sidebar"] a[href]';
    const path = gemini ? /^(?:\/u\/\d+)?\/app\/[a-zA-Z0-9_-]+\/?$/ : /^(?:\/g\/g-p-[\w-]+)?\/c\/[\w-]+\/?$/;
    const project = /^\/g\/g-p-[\w-]+\/project\/?$/;
    const links = [...document.querySelectorAll(anchors)];
    const landing = !gemini && project.test(location.pathname);
    if (landing) links.unshift(...document.querySelectorAll('main a[href]'));
    const items = [];
    const seen = new Set();
    for (const link of links) {
        const isProject = !gemini && project.test(link.pathname);
        if (link.origin !== location.origin || (!isProject && !path.test(link.pathname))) continue;
        const url = link.origin + link.pathname.replace(/\/$/, '');
        if (seen.has(url)) continue;
        seen.add(url);
        const label = link.querySelector('.conversation-title, [dir="auto"]') || link;
        const title = (label.textContent || link.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
        const scope = !gemini && link.pathname.startsWith('/g/') ? url.replace(/\/c\/[\w-]+$/, '/project')
            : landing && link.closest('main') ? location.origin + location.pathname.replace(/\/$/, '') : '';
        items.push({title: title || link.pathname, url, isProject, scope});
    }
    return items;
}
