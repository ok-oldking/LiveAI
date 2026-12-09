async limit => {
    const result = {projects: [], chats: []};
    const add = (list, title, path, max) => {
        if (max && list.length >= max) return;
        const url = new URL(path, location.origin).href;
        if (list.some(item => item.url === url)) return;
        title = String(title || '').replace(/\s+/g, ' ').trim();
        list.push({title: title || url, url});
    };
    const json = async (path, options) => {
        const response = await fetch(path, options);
        return response.ok ? response.json() : null;
    };
    try {
        const session = await json('/api/auth/session', {credentials: 'include'});
        const token = session && session.accessToken;
        if (token) {
            const headers = {Authorization: 'Bearer ' + token};
            const chats = await json(
                '/backend-api/conversations?offset=0&limit=' + limit + '&order=updated', {headers});
            for (const item of (chats && chats.items) || []) {
                if (item && typeof item.id === 'string') add(result.chats, item.title, '/c/' + item.id, limit);
            }
            const sidebar = await json('/backend-api/gizmos/snorlax/sidebar?conversations_per_gizmo=' + limit, {headers});
            for (const entry of (sidebar && sidebar.items) || []) {
                const gizmo = entry && entry.gizmo && (entry.gizmo.gizmo || entry.gizmo);
                const shortUrl = gizmo && String(gizmo.short_url || gizmo.id || '');
                if (shortUrl && shortUrl.startsWith('g-p-')) {
                    add(result.projects, gizmo.display && gizmo.display.name, '/g/' + shortUrl + '/project');
                    // The project's own recent chats.
                    const project = result.projects[result.projects.length - 1];
                    if (project && !project.chats) {
                        project.chats = [];
                        for (const item of (entry.conversations && entry.conversations.items) || []) {
                            if (item && typeof item.id === 'string') add(project.chats, item.title, '/g/' + shortUrl + '/c/' + item.id, limit);
                        }
                    }
                }
            }
        }
    } catch (_) {}
    const needProjects = !result.projects.length, needChats = !result.chats.length;
    for (const anchor of document.querySelectorAll('nav a[href], aside a[href]')) {
        let path;
        try { path = new URL(anchor.href).pathname; } catch (_) { continue; }
        if (needProjects && /^\/g\/g-p-[^/]+\/project\/?$/.test(path)) {
            add(result.projects, anchor.textContent, path);
        } else if (needChats && /^\/c\/[0-9A-Za-z-]+\/?$/.test(path)) {
            add(result.chats, anchor.textContent, path, limit);
        }
    }
    return result;
}
