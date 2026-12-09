targetLabel => {
    const menu = document.querySelector('gem-menu[data-test-id="gem-mode-menu"]');
    if (!menu) return null;
    const trigger = menu.querySelector('gem-menu-item[value="thinking_level"]');
    if (!trigger) return null;
    const subId = trigger.getAttribute('aria-controls');
    const sub = subId ? document.getElementById(subId) : null;
    if (!sub) return null;
    sub.querySelectorAll('[data-live-gpt-thinking-target]').forEach(
        el => el.removeAttribute('data-live-gpt-thinking-target')
    );
    const items = [...sub.querySelectorAll('gem-menu-item[role="menuitemradio"]')];
    const normalized = String(targetLabel || '').trim().toLowerCase();
    const match = items.find(el => {
        const label = (el.querySelector('.label')?.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
        return label === normalized;
    });
    if (!match) return null;
    match.setAttribute('data-live-gpt-thinking-target', '1');
    return subId;
}
