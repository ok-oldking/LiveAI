([buttonSelector, composerSelector, idleLabels, activeLabels]) => {
function liveGptComposerText(editor) {
    const clone = editor.cloneNode(true);
    clone.querySelectorAll('span.inline-chip, [data-at-mention-chip="true"]')
        .forEach(chip => chip.remove());
    // A detached clone has no layout, so innerText falls back to textContent;
    // keep paragraph breaks the way innerText would.
    clone.querySelectorAll('p, div, br').forEach(node => node.after('\n'));
    return (clone.textContent || '').replace(/[​﻿]/g, '').replace(/[ \t]+\n/g, '\n').trim();
}
    const visible = el => el.isConnected && el.getClientRects().length > 0;
    const buttons = [...document.querySelectorAll(buttonSelector)].filter(visible);
    const button = buttons[buttons.length - 1];
    const composer = [...document.querySelectorAll(composerSelector)].filter(visible)[0];
    const text = composer ? liveGptComposerText(composer) : null;
    const mic = window.__liveGptDictation || {opened: 0, error: '', connecting: false};
    const extra = {opened: mic.opened, error: mic.error};
    if (!button) return {state: 'missing', text, ...extra};
    const label = button.getAttribute('aria-label') || '';
    const icon = button.querySelector('mat-icon');
    const iconName = icon ? (icon.getAttribute('fonticon') || icon.getAttribute('data-mat-icon-name') || '') : '';
    let state = 'unknown';
    if (activeLabels.some(prefix => label.startsWith(prefix)) || iconName === 'stop') state = 'listening';
    else if (idleLabels.some(prefix => label.startsWith(prefix)) || iconName === 'mic') state = 'idle';
    if (state === 'listening') mic.connecting = false;
    else if (state === 'idle' && mic.connecting) {
        if (Date.now() - mic.openedAt < 15000) state = 'connecting';
        else mic.connecting = false;
    }
    const ready = !button.disabled && button.getAttribute('aria-disabled') !== 'true'
        && !button.closest('[inert], [aria-disabled="true"]');
    return {state, ready, text, ...extra};
}
