elements => elements.map(element => {
    const clone = element.cloneNode(true);
    clone.querySelectorAll('[aria-hidden="true"]').forEach(node => node.remove());
    return clone.textContent || '';
})
