editor => {
function liveGptComposerText(editor) {
    const clone = editor.cloneNode(true);
    clone.querySelectorAll('span.inline-chip, [data-at-mention-chip="true"]')
        .forEach(chip => chip.remove());
    // A detached clone has no layout, so innerText falls back to textContent;
    // keep paragraph breaks the way innerText would.
    clone.querySelectorAll('p, div, br').forEach(node => node.after('\n'));
    return (clone.textContent || '').replace(/[​﻿]/g, '').replace(/[ \t]+\n/g, '\n').trim();
}
return liveGptComposerText(editor);
}
