() => {
    const isVisible = el => {
        if (!el || !el.isConnected || !el.getClientRects().length) return false;
        const style = getComputedStyle(el);
        return style.visibility !== 'hidden' && style.display !== 'none';
    };
    const breakPattern = new RegExp(
        'try a short break'
        + '|take a short break'
        + '|chatting with gemini for a while'
        + '|take breaks when you[\'\\u2018\\u2019]re talking to an ai assistant'
        + '|(?:稍作休息|短暂休息|短暫休息|休息一下).{0,80}(?:gemini|ai\\s*助手|非人类|非人類|不是人类|不是人類)'
        + '|(?:聊了一会儿|聊了一會兒|聊了很久).{0,80}(?:休息|gemini)',
        'i'
    );
    const dismissLabelPattern = /^(?:got it|ok|okay|dismiss|close|continue|知道了|我知道了|好的|明白|了解|关闭|關閉)$/i;
    const containers = [
        ...document.querySelectorAll('mat-dialog-container, [role="dialog"], [role="alertdialog"], dialog[open]'),
        ...document.querySelectorAll('.cdk-overlay-pane'),
    ];
    for (const container of containers) {
        if (!isVisible(container)) continue;
        const text = (container.innerText || container.textContent || '').replace(/\s+/g, ' ').trim();
        if (!breakPattern.test(text)) continue;
        const buttons = [...container.querySelectorAll('button, [role="button"]')].filter(
            btn => isVisible(btn)
                && !btn.matches(':disabled')
                && btn.getAttribute('aria-disabled') !== 'true'
        );
        const target = buttons.find(btn => {
            const label = (btn.innerText || btn.textContent || btn.getAttribute('aria-label') || '')
                .replace(/\s+/g, ' ').trim();
            return dismissLabelPattern.test(label);
        }) || (buttons.length === 1 ? buttons[0] : null);
        if (!target) continue;
        target.click();
        return true;
    }
    return false;
}
