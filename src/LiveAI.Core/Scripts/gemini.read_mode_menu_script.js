() => {
    const menu = document.querySelector('gem-menu[data-test-id="gem-mode-menu"]');
    if (!menu) return null;
    const models = [...menu.querySelectorAll('gem-menu-item[role="menuitemradio"][data-mode-id]')].map(el => ({
        id: el.getAttribute('data-mode-id') || '',
        label: (el.querySelector('.label')?.textContent || '').replace(/\s+/g, ' ').trim(),
        sublabel: (el.querySelector('.sublabel')?.textContent || '').replace(/\s+/g, ' ').trim(),
        badge: (el.querySelector('.trailing-badge, .badge')?.textContent || '').replace(/\s+/g, ' ').trim(),
        checked: el.getAttribute('aria-checked') === 'true' || el.classList.contains('selected'),
        locked: Boolean(el.querySelector('mat-icon[fonticon="lock"], mat-icon[data-mat-icon-name="lock"]'))
            || (el.getAttribute('data-mode-id') || '').startsWith('upsell_'),
        disabled: el.getAttribute('aria-disabled') === 'true',
    }));
    const thinkTrigger = menu.querySelector('gem-menu-item[value="thinking_level"]');
    let thinkingHeader = '';
    const thinking = [];
    if (thinkTrigger) {
        thinkingHeader = (thinkTrigger.querySelector('.label')?.textContent || '').replace(/\s+/g, ' ').trim();
        const subId = thinkTrigger.getAttribute('aria-controls');
        const sub = subId ? document.getElementById(subId) : null;
        if (sub) {
            for (const el of sub.querySelectorAll('gem-menu-item[role="menuitemradio"]')) {
                const label = (el.querySelector('.label')?.textContent || '').replace(/\s+/g, ' ').trim();
                if (!label) continue;
                thinking.push({
                    label,
                    sublabel: (el.querySelector('.sublabel')?.textContent || '').replace(/\s+/g, ' ').trim(),
                    checked: el.getAttribute('aria-checked') === 'true' || el.classList.contains('selected'),
                    disabled: el.getAttribute('aria-disabled') === 'true',
                });
            }
        }
    }
    return {
        models,
        hasThinking: Boolean(thinkTrigger),
        thinkingHeader,
        thinking,
    };
}
