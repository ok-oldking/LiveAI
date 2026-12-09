async () => {
    const title = (document.title || '').toLowerCase();
    if (title.includes('just a moment')) return false;
    try {
        const response = await fetch('/api/auth/session', {credentials: 'include'});
        if (response.ok) {
            const data = await response.json();
            return Boolean(data && (data.user || data.accessToken));
        }
    } catch (_) {}
    const visible = sel => [...document.querySelectorAll(sel)].some(el => el.getClientRects().length > 0);
    if (visible('[data-testid="login-button"]')) return false;
    if (visible('[data-testid="profile-button"]')) return true;
    return null;
}
