skillName => {
    const panel = document.querySelector('#at-mentions-v2-panel, .at-mentions-v2-panel[role="menu"]');
    if (!panel) return false;
    panel.querySelectorAll('[data-live-gpt-skill-target]').forEach(
        el => el.removeAttribute('data-live-gpt-skill-target')
    );
    const skillGroups = [...panel.querySelectorAll('.at-mentions-v2-group')].filter(group => {
        if (group.querySelector('mat-icon[fonticon="contract"], mat-icon[data-mat-icon-name="contract"], button[jslog^="357502"]')) {
            return true;
        }
        const heading = (group.querySelector('.at-mentions-v2-group-title')?.textContent || '').trim();
        return /^(?:skills|技能)$/i.test(heading);
    });
    const candidates = [];
    for (const group of skillGroups) {
        for (const button of group.querySelectorAll('button.at-mentions-v2-item, button[role="menuitem"]')) {
            if (button.querySelector('mat-icon[fonticon="grid_view"], mat-icon[data-mat-icon-name="grid_view"]')) {
                continue;
            }
            const jslog = button.getAttribute('jslog') || '';
            if (jslog.startsWith('357503')) continue;
            const titleEl = button.querySelector('.at-mentions-v2-item-title');
            const title = (titleEl ? titleEl.textContent : button.textContent || '').replace(/\s+/g, ' ').trim();
            if (title) candidates.push({button, title});
        }
    }
    const target = candidates.find(item => item.title === skillName)
        || candidates.find(item => item.title.toLowerCase() === skillName.toLowerCase());
    if (!target) return false;
    target.button.setAttribute('data-live-gpt-skill-target', '1');
    return true;
}
