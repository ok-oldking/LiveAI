() => {
    const menu = document.querySelector('[role="menu"]:has([data-model-picker-view])')
        || document.querySelector('[role="menu"][class*="ModelPicker"]');
    if (!menu) return null;
    const viewEl = menu.querySelector('[data-model-picker-view]');
    const view = viewEl ? (viewEl.getAttribute('data-model-picker-view') || '') : '';
    const slider = menu.querySelector('[role="slider"]');
    const status = (menu.querySelector('[role="status"]')?.textContent || '').replace(/\s+/g, ' ').trim();
    const toggle = menu.querySelector('[data-model-picker-view-toggle]');
    const toggleLabel = toggle ? (toggle.innerText || '').trim() : '';
    const models = [];
    const seen = new Set();
    for (const el of menu.querySelectorAll('[role="menuitemradio"]')) {
        const spans = [...el.querySelectorAll('span')]
            .map(s => (s.textContent || '').replace(/\s+/g, ' ').trim())
            .filter(Boolean);
        const name = spans[0] || (el.innerText || '').split('\n')[0].trim();
        if (!name || seen.has(name)) continue;
        seen.add(name);
        const sublabel = spans.slice(1).join(' ');
        const checked = el.getAttribute('aria-checked') === 'true'
            || el.getAttribute('data-model-selected') === 'true';
        const disabled = el.getAttribute('aria-disabled') === 'true';
        const locked = Boolean(el.querySelector('[aria-describedby]') && /locked/i.test(el.textContent || ''));
        models.push({name, sublabel, checked, disabled, locked});
    }
    return {
        view,
        status,
        toggleLabel,
        slider: slider ? {
            min: Number(slider.getAttribute('aria-valuemin')),
            max: Number(slider.getAttribute('aria-valuemax')),
            now: Number(slider.getAttribute('aria-valuenow')),
        } : null,
        models,
    };
}
