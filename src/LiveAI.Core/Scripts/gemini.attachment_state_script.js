elements => {
    if (!elements.length) return 'missing';
    const text = elements.map(element => element.textContent || '').join(' ');
    if (/upload failed|failed to upload|couldn't upload|unable to upload|上传失败|上傳失敗/i.test(text)) {
        return 'failed';
    }
    const busy = elements.some(element =>
        element.querySelector(
            'mat-spinner, mat-progress-spinner, [role="progressbar"], [aria-busy="true"], .loading'
        )
    );
    if (busy) return 'pending';
    const ready = elements.every(element => {
        const img = element.querySelector('img');
        if (img) return img.complete && img.naturalWidth > 0;
        return Boolean(element.querySelector('button'));
    });
    return ready ? 'ready' : 'pending';
}
