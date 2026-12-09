() => {
    const visible = sel => [...document.querySelectorAll(sel)].some(el => el.getClientRects().length > 0);
    if (visible('a[href*="accounts.google.com/ServiceLogin"], a[href*="accounts.google.com/signin"], a[href*="accounts.google.com/v3/signin"]')) {
        return false;
    }
    if (visible('a[href*="accounts.google.com/SignOutOptions"], button[aria-label*="Google Account"], button[aria-label*="Google 账号"], button[aria-label*="Google 帳戶"]')) {
        return true;
    }
    if (visible('rich-textarea div.ql-editor[contenteditable="true"][role="textbox"], div.ql-editor[contenteditable="true"][role="textbox"]')) {
        return true;
    }
    return null;
}
