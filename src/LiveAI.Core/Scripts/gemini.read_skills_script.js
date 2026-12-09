() => {
    const panel = document.querySelector('#at-mentions-v2-panel, .at-mentions-v2-panel[role="menu"]');
    if (!panel) return [];
    const skillGroups = [...panel.querySelectorAll('.at-mentions-v2-group')].filter(group => {
        if (group.querySelector('mat-icon[fonticon="contract"], mat-icon[data-mat-icon-name="contract"], button[jslog^="357502"]')) {
            return true;
        }
        const heading = (group.querySelector('.at-mentions-v2-group-title')?.textContent || '').trim();
        return /^(?:skills|技能)$/i.test(heading);
    });
    const skills = [];
    const seen = new Set();
    for (const group of skillGroups) {
        for (const button of group.querySelectorAll('button.at-mentions-v2-item, button[role="menuitem"]')) {
            if (button.querySelector('mat-icon[fonticon="grid_view"], mat-icon[data-mat-icon-name="grid_view"]')) {
                continue;
            }
            const jslog = button.getAttribute('jslog') || '';
            if (jslog.startsWith('357503')) continue;
            const titleEl = button.querySelector('.at-mentions-v2-item-title');
            const title = (titleEl ? titleEl.textContent : button.textContent || '').replace(/\s+/g, ' ').trim();
            if (!title || /^(?:view all skills|查看所有技能|查看全部技能|檢視所有技能)$/i.test(title)) {
                continue;
            }
            if (seen.has(title)) continue;
            seen.add(title);
            skills.push(title);
        }
    }
    return skills;
}
