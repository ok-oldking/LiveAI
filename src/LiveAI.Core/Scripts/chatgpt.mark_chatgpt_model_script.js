targetName => {
    const menu = document.querySelector('[role="menu"]:has([data-model-picker-view])')
        || document.querySelector('[role="menu"][class*="ModelPicker"]');
    if (!menu) return false;
    menu.querySelectorAll('[data-live-gpt-model-target]').forEach(
        el => el.removeAttribute('data-live-gpt-model-target')
    );
    const normalized = String(targetName || '').trim().toLowerCase();
    for (const el of menu.querySelectorAll('[role="menuitemradio"]')) {
        const spans = [...el.querySelectorAll('span')]
            .map(s => (s.textContent || '').replace(/\s+/g, ' ').trim())
            .filter(Boolean);
        const name = (spans[0] || (el.innerText || '').split('\n')[0].trim()).toLowerCase();
        if (name === normalized) {
            el.setAttribute('data-live-gpt-model-target', '1');
            return true;
        }
    }
    return false;
}
