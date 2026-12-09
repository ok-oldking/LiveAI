async element => {
    const citationSelector = [
        '[data-testid="webpage-citation-pill"]',
        '[data-testid="webpage-citation-card"]',
        'span[data-search-result-target]:has([data-testid="chatgpt-citation"])',
        '[data-testid="chatgpt-citation"]', '[data-content-reference-start]',
        '[data-d-component="popover-trigger"]:has([data-d-component="badge"])',
        '[data-d-component="badge"][data-d-hoverable]'
    ].join(',');
    const webURL = value => {
        if (typeof value !== 'string' || !value.trim()) return null;
        try {
            const url = new URL(value, element.ownerDocument.baseURI);
            return ['http:', 'https:'].includes(url.protocol) ? url.href : null;
        } catch (_) { return null; }
    };
    const citations = new Map();
    // Title, snippet and site name for each cited URL, shown on hover.
    const details = new Map();
    const firstText = (value, keys) => {
        for (const key of keys) {
            const text = value[key];
            if (typeof text === 'string' && text.trim()) return text.replace(/\s+/g, ' ').trim();
        }
        return '';
    };
    for (const node of element.querySelectorAll(citationSelector)) {
        if (node.parentElement && node.parentElement.closest(citationSelector)) continue;
        const label = (node.textContent || '').replace(/\s+/g, ' ').trim() || 'Source';
        const links = new Map();
        for (const anchor of [node, node.closest('a[href]'), ...node.querySelectorAll('a[href], [data-url], [data-href]')].filter(Boolean)) {
            const url = webURL(anchor.getAttribute('href') || anchor.getAttribute('data-url') || anchor.getAttribute('data-href'));
            if (url) links.set(url, (anchor.textContent || label).trim());
        }
        // Citation popovers can keep their source URLs in component props
        // until opened. Read only the props near this citation, without clicks.
        {
            const fromProps = new Map();
            const fiberKey = Object.keys(node).find(key => key.startsWith('__reactFiber$'));
            let fiber = fiberKey && node[fiberKey];
            for (let level = 0; fiber && level < 8; level++, fiber = fiber.return) {
                const seen = new Set();
                let budget = 250;
                const visit = (value, depth) => {
                    if (!value || typeof value !== 'object' || depth > 6 || budget-- <= 0
                        || seen.has(value) || value instanceof Node) return;
                    seen.add(value);
                    for (const [key, child] of Object.entries(value)) {
                        if (['url', 'href', 'source_url'].includes(key)) {
                            const url = webURL(child);
                            if (url) {
                                fromProps.set(url, String(value.title || value.name || label));
                                const info = details.get(url) || {};
                                details.set(url, {
                                    title: info.title || firstText(value, ['title', 'name']),
                                    snippet: info.snippet || firstText(value, ['snippet', 'description', 'summary', 'text']),
                                    site: info.site || firstText(value, ['attribution', 'site_name', 'siteName', 'publisher', 'source']),
                                });
                            }
                        } else if (!['ref', '_owner', 'return', 'stateNode'].includes(key)) visit(child, depth + 1);
                    }
                };
                visit(fiber.memoizedProps, 0);
                if (fromProps.size || fiber.stateNode === element) break;
            }
            if (!links.size) for (const [url, title] of fromProps) links.set(url, title);
        }
        if (!links.size) {
            // Some closed badges expose only a favicon's source domain. Link
            // to that site's home page rather than inventing an article URL.
            for (const image of node.querySelectorAll('[data-d-component="favicon"] img[src], img[src*="/s2/favicons"]')) {
                try {
                    const favicon = new URL(image.getAttribute('src'), element.ownerDocument.baseURI);
                    const domain = favicon.searchParams.get('domain') || favicon.searchParams.get('domain_url');
                    if (!domain) continue;
                    const site = new URL(domain.includes('://') ? domain : `https://${domain}`);
                    if (['http:', 'https:'].includes(site.protocol)) links.set(site.origin + '/', label);
                } catch (_) {}
            }
        }
        if (!links.size) {
            const chat = new URL(element.ownerDocument.URL);
            // Some closed popovers expose no source URL. Make the badge open
            // the original conversation, where its sources can be inspected.
            if (chat.protocol === 'https:' && ['chatgpt.com', 'www.chatgpt.com'].includes(chat.hostname)
                && chat.pathname.startsWith('/c/')) links.set(chat.href, `${label} (ChatGPT)`);
        }
        for (const [url, title] of links) {
            const visibleLabel = title.includes(label) ? title : `${label} · ${title}`;
            // Different closed badges can share the same conversation URL.
            // URL-only deduplication must not discard the later source names.
            const key = `${url}\n${visibleLabel}`;
            if (!citations.has(key)) citations.set(key, {url, label: visibleLabel});
        }
    }
    const clone = element.cloneNode(true);
    const liveAll = element.querySelectorAll('*');
    const cloneAll = clone.querySelectorAll('*');
    const cloneFor = liveNode => {
        const idx = Array.prototype.indexOf.call(liveAll, liveNode);
        return idx >= 0 ? cloneAll[idx] : null;
    };
    const isVisibleColor = value => {
        if (!value || typeof value !== 'string') return false;
        const text = value.trim().toLowerCase();
        if (!text || text === 'transparent' || text.startsWith('var(')) return false;
        const rgba = text.match(/^rgba\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*([0-9.]+)\s*\)$/);
        if (rgba && parseFloat(rgba[4]) <= 0.01) return false;
        return /^(?:#[0-9a-f]{3,8}|rgba?\()/i.test(text);
    };
    const resolveBgColor = liveNode => {
        try {
            const computed = getComputedStyle(liveNode).backgroundColor;
            if (isVisibleColor(computed)) return computed;
        } catch (_) {}
        const inlineBg = liveNode.style && liveNode.style.backgroundColor;
        if (isVisibleColor(inlineBg)) return inlineBg;
        const smooth = liveNode.style && liveNode.style.getPropertyValue('--smoothing-background-color');
        if (isVisibleColor(smooth)) return smooth.trim();
        return '';
    };
    const resolveCellAlign = liveCell => {
        const dAlign = (liveCell.getAttribute('data-d-align') || '').toLowerCase();
        if (dAlign === 'end' || dAlign === 'right') return 'right';
        if (dAlign === 'center') return 'center';
        if (dAlign === 'start' || dAlign === 'left') return 'left';
        const attrAlign = (liveCell.getAttribute('align') || '').toLowerCase();
        if (['left', 'center', 'right'].includes(attrAlign)) return attrAlign;
        const inlineAlign = (liveCell.style && liveCell.style.textAlign || '').toLowerCase();
        if (inlineAlign === 'right' || inlineAlign === 'end') return 'right';
        if (inlineAlign === 'center') return 'center';
        if (inlineAlign === 'left' || inlineAlign === 'start') return 'left';
        if (liveCell.hasAttribute('data-d-component')) {
            return 'left';
        }
        try {
            const textAlign = (getComputedStyle(liveCell).textAlign || '').toLowerCase();
            if (textAlign === 'right' || textAlign === 'end') return 'right';
            if (textAlign === 'center' && liveCell.tagName !== 'TH') return 'center';
            if (textAlign === 'left' || textAlign === 'start') return 'left';
        } catch (_) {}
        return liveCell.tagName === 'TH' ? 'left' : '';
    };
    // Resolve cell alignments and mark last rows/columns while live styles exist.
    liveAll.forEach((live, index) => {
        const mirror = cloneAll[index];
        if (!mirror) return;
        if (live.tagName === 'TH' || live.tagName === 'TD') {
            const align = resolveCellAlign(live);
            if (align) mirror.setAttribute('data-live-gpt-align', align);
        }
    });
    for (const table of clone.querySelectorAll('table')) {
        const rows = Array.from(table.querySelectorAll('tr')).filter(row => row.closest('table') === table);
        if (rows.length) rows[rows.length - 1].setAttribute('data-live-gpt-last-row', 'true');
        for (const row of rows) {
            const cells = Array.from(row.children).filter(cell => cell.tagName === 'TH' || cell.tagName === 'TD');
            if (cells.length) cells[cells.length - 1].setAttribute('data-live-gpt-last-col', 'true');
        }
    }
    // Resolve srcset and relative paths while the images still belong to the page.
    const liveImages = element.querySelectorAll('img');
    clone.querySelectorAll('img').forEach((image, index) => {
        const live = liveImages[index];
        let source = live.currentSrc || live.src || '';
        if (source.startsWith('blob:') && live.complete && live.naturalWidth) {
            try {
                const canvas = element.ownerDocument.createElement('canvas');
                canvas.width = live.naturalWidth;
                canvas.height = live.naturalHeight;
                canvas.getContext('2d').drawImage(live, 0, 0);
                source = canvas.toDataURL('image/png');
            } catch (_) {}
        }
        image.setAttribute('src', source);
        if (live.naturalWidth && live.naturalHeight) {
            image.setAttribute('width', live.naturalWidth);
            image.setAttribute('height', live.naturalHeight);
        }
    });
    // Detect HTML horizontal bar charts (such as ChatGPT DIL bar cards) using
    // live computed colors and widths before stripping wrapper divs.
    const detectBarTrack = liveTrack => {
        if (!liveTrack || (liveTrack.tagName !== 'DIV' && liveTrack.tagName !== 'SPAN')) return null;
        if (liveTrack.getAttribute('data-d-component') === 'loading-block') return null;
        if ((liveTrack.textContent || '').trim()) return null;
        if (liveTrack.querySelector('img, svg, canvas, table, button, a')) return null;
        if (liveTrack.children.length !== 1) return null;
        const fill = liveTrack.firstElementChild;
        if (!fill || fill.children.length > 0 || (fill.textContent || '').trim()) return null;
        if (fill.getAttribute('data-d-component') === 'loading-block') return null;
        const color = resolveBgColor(fill);
        if (!color) return null;
        const pctMatch = (fill.style && fill.style.width || '').trim().match(/^(\d+(?:\.\d+)?)%$/);
        let percent = pctMatch ? parseFloat(pctMatch[1]) : null;
        const trackRect = liveTrack.getBoundingClientRect ? liveTrack.getBoundingClientRect() : {width: 0, height: 0};
        const fillRect = fill.getBoundingClientRect ? fill.getBoundingClientRect() : {width: 0, height: 0};
        if (percent === null) {
            if (trackRect.width >= 40 && trackRect.height >= 4 && trackRect.height <= 48
                && fillRect.height >= 4 && fillRect.width >= 0 && fillRect.width <= trackRect.width + 1) {
                percent = (fillRect.width / trackRect.width) * 100;
            } else {
                return null;
            }
        }
        const rawHeight = parseFloat(fill.style && fill.style.height)
            || parseFloat(liveTrack.style && liveTrack.style.height)
            || Math.round(fillRect.height) || 22;
        const height = Math.max(8, Math.min(32, Math.round(rawHeight)));
        return {
            percent: Math.round(Math.max(0, Math.min(100, percent)) * 100) / 100,
            color,
            height,
        };
    };
    const extractBarItem = (liveItem, liveTrack, trackInfo) => {
        const readCleanText = el => {
            const copy = el.cloneNode(true);
            copy.querySelectorAll('button, svg, [aria-hidden="true"], [data-d-component="spacer"]').forEach(n => n.remove());
            return (copy.textContent || '').replace(/\s+/g, ' ').trim();
        };
        let label = '';
        let value = '';
        const siblings = Array.from(liveItem.children).filter(child => child !== liveTrack);
        const headerRow = siblings.find(child => child.matches('[data-d-component="row"]')) || siblings[0];
        if (siblings.length === 1 && headerRow) {
            const parts = Array.from(headerRow.children)
                .filter(child => !child.matches('[data-d-component="spacer"], button, svg, [aria-hidden="true"]'))
                .map(readCleanText).filter(Boolean);
            if (parts.length >= 2) {
                label = parts[0];
                value = parts[parts.length - 1];
            } else if (parts.length === 1) {
                label = parts[0];
            }
        } else if (siblings.length >= 2) {
            const parts = siblings.map(readCleanText).filter(Boolean);
            if (parts.length >= 2) {
                label = parts[0];
                value = parts[parts.length - 1];
            } else if (parts.length === 1) {
                label = parts[0];
            }
        }
        if (!label && !value) return null;
        return {label, value, percent: trackInfo.percent, color: trackInfo.color, height: trackInfo.height};
    };
    const barGroups = new Map();
    liveAll.forEach(live => {
        const trackInfo = detectBarTrack(live);
        if (!trackInfo || !live.parentElement || !live.parentElement.parentElement) return;
        const liveItem = live.parentElement;
        const liveGroup = liveItem.parentElement;
        const parsed = extractBarItem(liveItem, live, trackInfo);
        if (!parsed) return;
        if (!barGroups.has(liveGroup)) barGroups.set(liveGroup, []);
        barGroups.get(liveGroup).push({liveItem, item: parsed});
    });
    for (const [liveGroup, entries] of barGroups.entries()) {
        const isCard = liveGroup.matches('[data-d-component="card"]');
        if (entries.length < 2 && !isCard) continue;
        const cloneGroup = cloneFor(liveGroup);
        if (!cloneGroup || !clone.contains(cloneGroup)) continue;
        const itemSet = new Set(entries.map(e => e.liveItem));
        const directChildren = Array.from(liveGroup.children);
        const firstBarIdx = directChildren.findIndex(c => itemSet.has(c));
        const lastBarIdx = directChildren.length - 1 - [...directChildren].reverse().findIndex(c => itemSet.has(c));
        let title = '';
        let caption = '';
        let onlyChartChildren = true;
        directChildren.forEach((child, idx) => {
            if (itemSet.has(child)) return;
            const text = (child.textContent || '').replace(/\s+/g, ' ').trim();
            if (!text) return;
            if (idx < firstBarIdx && !title && child.matches('h1, h2, h3, h4, h5, h6, [data-d-component="title"]')) {
                title = text;
            } else if (idx > lastBarIdx && !caption && child.matches('[data-d-component="caption"], p, span, div')) {
                caption = text;
            } else {
                onlyChartChildren = false;
            }
        });
        const payload = JSON.stringify({title, items: entries.map(e => e.item), caption});
        if (isCard || onlyChartChildren) {
            cloneGroup.setAttribute('data-live-gpt-barchart', payload);
        } else {
            const firstCloneItem = cloneFor(entries[0].liveItem);
            if (firstCloneItem && firstCloneItem.parentElement) {
                const holder = clone.ownerDocument.createElement('div');
                holder.setAttribute('data-live-gpt-barchart', JSON.stringify({title: '', items: entries.map(e => e.item), caption: ''}));
                firstCloneItem.parentElement.insertBefore(holder, firstCloneItem);
                entries.forEach(e => {
                    const clonedItem = cloneFor(e.liveItem);
                    if (clonedItem && clonedItem.parentElement) clonedItem.remove();
                });
            }
        }
    }
    // Preserve canvas charts and large chart SVGs as images before removing
    // decorative icon SVGs, and exclude their containers from speech.
    const markChartContainer = cloneNode => {
        const container = cloneNode.closest(
            '.recharts-wrapper, [data-d-component*="chart" i], [role="graphics-document"], [data-d-component="card"]'
        );
        if (container && container !== clone) {
            container.setAttribute('data-live-gpt-chart-container', 'true');
        }
    };
    liveAll.forEach((live, index) => {
        const mirror = cloneAll[index];
        if (!mirror || !clone.contains(mirror)) return;
        if (mirror.closest('[data-live-gpt-barchart]')) return;
        if (live.tagName === 'CANVAS') {
            const rect = live.getBoundingClientRect ? live.getBoundingClientRect() : {width: 0, height: 0};
            const w = Math.round(rect.width || live.width || 0);
            const h = Math.round(rect.height || live.height || 0);
            if (w >= 40 && h >= 40) {
                try {
                    const dataUrl = live.toDataURL('image/png');
                    if (dataUrl && dataUrl.startsWith('data:image/png;base64,')) {
                        const img = clone.ownerDocument.createElement('img');
                        img.setAttribute('src', dataUrl);
                        img.setAttribute('alt', live.getAttribute('aria-label') || 'Chart');
                        img.setAttribute('width', String(w));
                        img.setAttribute('height', String(h));
                        img.setAttribute('data-live-gpt-chart', 'image');
                        markChartContainer(mirror);
                        mirror.replaceWith(img);
                    }
                } catch (_) {}
            }
        } else if (live.tagName === 'svg' || live.tagName === 'SVG') {
            if (live.closest('button, a, [data-d-component="icon"], [data-d-component="badge"]')) return;
            const rect = live.getBoundingClientRect ? live.getBoundingClientRect() : {width: 0, height: 0};
            const w = Math.round(rect.width || parseFloat(live.getAttribute('width')) || 0);
            const h = Math.round(rect.height || parseFloat(live.getAttribute('height')) || 0);
            const inChartWrapper = Boolean(live.closest(
                '.recharts-wrapper, [data-d-component*="chart" i], [class*="chart" i], [role="graphics-document"]'
            ));
            if ((w >= 120 && h >= 80) || (inChartWrapper && w >= 60 && h >= 40)) {
                try {
                    const svgCopy = live.cloneNode(true);
                    svgCopy.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
                    svgCopy.setAttribute('width', String(w));
                    svgCopy.setAttribute('height', String(h));
                    if (!svgCopy.getAttribute('viewBox')) svgCopy.setAttribute('viewBox', `0 0 ${w} ${h}`);
                    const liveSvgNodes = live.querySelectorAll('*');
                    const copySvgNodes = svgCopy.querySelectorAll('*');
                    liveSvgNodes.forEach((srcNode, i) => {
                        const dstNode = copySvgNodes[i];
                        if (!dstNode) return;
                        try {
                            const cs = getComputedStyle(srcNode);
                            for (const prop of ['fill', 'stroke', 'color', 'font-size', 'font-family', 'font-weight', 'opacity']) {
                                const val = cs.getPropertyValue(prop);
                                if (val && !val.includes('var(')) dstNode.style.setProperty(prop, val);
                            }
                        } catch (_) {}
                    });
                    const xml = new XMLSerializer().serializeToString(svgCopy);
                    const encoded = btoa(unescape(encodeURIComponent(xml)));
                    const img = clone.ownerDocument.createElement('img');
                    img.setAttribute('src', 'data:image/svg+xml;base64,' + encoded);
                    img.setAttribute('alt', live.getAttribute('aria-label') || 'Chart');
                    img.setAttribute('width', String(w));
                    img.setAttribute('height', String(h));
                    img.setAttribute('data-live-gpt-chart', 'image');
                    markChartContainer(mirror);
                    mirror.replaceWith(img);
                } catch (_) {}
            }
        }
    });
    for (const block of clone.querySelectorAll('code-block, [data-markdown-copy="code-block"], pre')) {
        if (block.parentElement && block.parentElement.closest('code-block, [data-markdown-copy="code-block"]')) continue;
        const header = block.querySelector('[data-markdown-copy="exclude"], .code-block-decoration');
        const label = header && (
            header.querySelector('.truncate')
            || Array.from(header.children).find(
                child => (child.tagName === 'DIV' || child.tagName === 'SPAN')
                    && !child.querySelector('button')
                    && !child.closest('button')
                    && (child.textContent || '').trim()
            )
        );
        const code = block.querySelector('code');
        const language = (label && label.textContent.trim()) ||
            (code && code.className.match(/(?:^|\s)language-([^\s]+)/) || [])[1];
        if (language) block.setAttribute('data-live-gpt-language', language);
    }
    // Copyable snippets (e.g. a game command) render as a row of inline code
    // beside a "Copy" button. Turn them into code blocks so the reply view
    // gives them a copy button too.
    for (const row of clone.querySelectorAll('[data-d-component="row"]')) {
        if (!clone.contains(row) || row.querySelector('pre, [data-markdown-copy="code-block"]')
            || !Array.from(row.children).some(child => child.tagName === 'BUTTON')) continue;
        const codes = row.querySelectorAll('code');
        if (!codes.length) continue;
        const pre = row.ownerDocument.createElement('pre');
        const code = row.ownerDocument.createElement('code');
        code.textContent = Array.from(codes, node => node.textContent).join('\n');
        pre.appendChild(code);
        row.replaceWith(pre);
    }
    // KaTeX draws formulas for the eye only (hidden from screen readers) and keeps the TeX
    // source beside them. Show that source as code: it survives the reduction intact.
    for (const math of clone.querySelectorAll('.katex')) {
        const tex = math.querySelector('annotation[encoding="application/x-tex"]');
        if (!tex || !clone.contains(math)) continue;
        const code = clone.ownerDocument.createElement('code');
        code.textContent = tex.textContent.trim();
        const display = math.closest('.katex-display');
        if (display) {
            const paragraph = clone.ownerDocument.createElement('p');
            paragraph.appendChild(code);
            display.replaceWith(paragraph);
        } else math.replaceWith(code);
    }
    clone.querySelectorAll([
        '[data-markdown-copy="exclude"]',
        '.code-block-decoration',
        '[data-d-component="shimmer-text"]',
        '[class*="cadencedShimmer-"]',
        '[class~="group/activity-header"]', '[class~="group/agent-activity"]',
        '[data-user-message-bubble]', '[data-chatgpt-search-unit-key$=":user"]',
        '[aria-hidden="true"]', '[hidden]',
        '[data-testid="webpage-citation-pill"]',
        '[data-testid="webpage-citation-card"]',
        'span[data-search-result-target]:has([data-testid="chatgpt-citation"])',
        '[data-testid="chatgpt-citation"]',
        '[data-content-reference-start]',
        '[data-d-component="popover-trigger"]:has([data-d-component="badge"])',
        '[data-d-component="badge"][data-d-hoverable]',
        'button', '[role="button"]:not(a[href])',
        'script', 'style', 'iframe', 'svg', '.sr-only'
    ].join(',')).forEach(node => node.remove());

    // Code editors (CodeMirror) put each line in its own element with no newline
    // characters, so textContent would run every line together.
    const codeText = block => {
        const lines = block.querySelectorAll('.cm-line');
        if (lines.length) return Array.from(lines, line => line.textContent || '').join('\n');
        const root = block.querySelector('code') || block.querySelector('pre') || block;
        let out = '';
        const walk = node => {
            if (node.nodeType === Node.TEXT_NODE) { out += node.textContent; return; }
            if (node.nodeType !== Node.ELEMENT_NODE) return;
            if (node.tagName === 'BR') { out += '\n'; return; }
            const lineBlock = ['DIV', 'P', 'LI', 'TR'].includes(node.tagName);
            if (lineBlock && out && !out.endsWith('\n')) out += '\n';
            node.childNodes.forEach(walk);
            if (lineBlock && out && !out.endsWith('\n')) out += '\n';
        };
        walk(root);
        return out.replace(/\n+$/, '');
    };
    // The reply view draws raster images only, so turn chart SVGs into PNGs here.
    // Results are cached on the page: the reply is read again on every poll.
    const svgCache = window.__liveAiSvgPng || (window.__liveAiSvgPng = new Map());
    const svgToPng = (source, width, height) => new Promise(resolve => {
        const picture = new Image();
        const timer = setTimeout(() => resolve(null), 2000);
        picture.onload = () => {
            clearTimeout(timer);
            try {
                const scale = Math.max(1, Math.min(3, window.devicePixelRatio || 1));
                const canvas = element.ownerDocument.createElement('canvas');
                canvas.width = Math.round((width || picture.naturalWidth || 300) * scale);
                canvas.height = Math.round((height || picture.naturalHeight || 150) * scale);
                canvas.getContext('2d').drawImage(picture, 0, 0, canvas.width, canvas.height);
                resolve(canvas.toDataURL('image/png'));
            } catch (_) { resolve(null); }
        };
        picture.onerror = () => { clearTimeout(timer); resolve(null); };
        picture.src = source;
    });
    for (const image of clone.querySelectorAll('img[src^="data:image/svg+xml"]')) {
        const source = image.getAttribute('src');
        let png = svgCache.get(source);
        if (png === undefined) {
            png = await svgToPng(source, parseFloat(image.getAttribute('width')), parseFloat(image.getAttribute('height')));
            if (svgCache.size >= 40) svgCache.clear();
            svgCache.set(source, png);
        }
        if (png) image.setAttribute('src', png);
    }

    const escape = text => text.replace(/&/g, '&amp;').replace(/</g, '&lt;')
        .replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    // div is kept so separate rows (checklist items, chart legends) stay on their own lines.
    const allowed = new Set(['p', 'br', 'strong', 'b', 'em', 'i', 'u', 's', 'del', 'div',
        'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'ul', 'ol', 'li', 'blockquote',
        'pre', 'code', 'table', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td',
        'hr', 'sub', 'sup']);
    const blocks = new Set(['p', 'div', 'section', 'article', 'li', 'blockquote',
        'pre', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'tr']);
    // `speech` mirrors `text` but leaves out code blocks (including "Plain
    // text" blocks), tables, charts, and link/pill badges, which are shown on
    // screen but must not be read aloud.
    const serialize = node => {
        if (node.nodeType === Node.TEXT_NODE) {
            return {text: node.textContent, speech: node.textContent, html: escape(node.textContent), hasBadge: false};
        }
        if (node.nodeType !== Node.ELEMENT_NODE) return {text: '', speech: '', html: '', hasBadge: false};
        if (node.hasAttribute('data-live-gpt-barchart')) {
            try {
                const chart = JSON.parse(node.getAttribute('data-live-gpt-barchart') || '{}');
                const items = Array.isArray(chart.items) ? chart.items : [];
                if (items.length) {
                    const textLines = [];
                    if (chart.title) textLines.push(chart.title);
                    const itemHtml = items.map(item => {
                        textLines.push(item.value ? `${item.label}: ${item.value}` : item.label);
                        return `<div data-live-gpt-bar-item="" data-live-gpt-bar-percent="${escape(String(item.percent))}" `
                            + `data-live-gpt-bar-color="${escape(String(item.color || ''))}" `
                            + `data-live-gpt-bar-height="${escape(String(item.height || 22))}">`
                            + `<span data-live-gpt-bar-label="">${escape(String(item.label || ''))}</span>`
                            + `<span data-live-gpt-bar-value="">${escape(String(item.value || ''))}</span></div>`;
                    }).join('');
                    if (chart.caption) textLines.push(chart.caption);
                    const titleHtml = chart.title
                        ? `<div data-live-gpt-chart-title="">${escape(String(chart.title))}</div>` : '';
                    const captionHtml = chart.caption
                        ? `<div data-live-gpt-chart-caption="">${escape(String(chart.caption))}</div>` : '';
                    return {
                        text: textLines.join('\n') + '\n',
                        speech: '\n',
                        html: `<div data-live-gpt-chart="bar">${titleHtml}${itemHtml}${captionHtml}</div>`,
                        hasBadge: false,
                    };
                }
            } catch (_) {}
        }
        const tag = node.tagName.toLowerCase();
        if (tag === 'img') {
            const source = node.getAttribute('src') || '';
            if (!webURL(source) && !/^data:image\/(?:png|jpe?g|gif|webp|bmp|svg\+xml);base64,/i.test(source)) {
                return {text: '', speech: '', html: '', hasBadge: false};
            }
            const size = ['width', 'height'].map(attr => {
                const value = node.getAttribute(attr);
                return /^[1-9][0-9]*$/.test(value || '') ? ` ${attr}="${value}"` : '';
            }).join('');
            const chartAttr = node.getAttribute('data-live-gpt-chart') === 'image' ? ' data-live-gpt-chart="image"' : '';
            return {text: '', speech: '', html: `<img src="${escape(source)}" alt="${escape(node.getAttribute('alt') || '')}"${size}${chartAttr}>`, hasBadge: false};
        }
        if (node.matches('[data-d-component="grid"]') && node.querySelector('img')) {
            const cells = Array.from(node.children, serialize);
            return {text: cells.map(cell => cell.text).join(''),
                speech: cells.map(cell => cell.speech).join(''), html:
                '<table border="0" cellspacing="8" cellpadding="0"><tr>' +
                cells.map(cell => `<td>${cell.html}</td>`).join('') + '</tr></table>',
                hasBadge: false};
        }
        if (node.matches('[data-d-component="grid"]') && node.querySelector(':scope > [data-d-component="grid-item"]')) {
            const cells = Array.from(node.children).filter(child => child.matches('[data-d-component="grid-item"]')).map(serialize);
            return {
                text: cells.map(cell => cell.text.trim()).filter(Boolean).join('\n') + '\n',
                speech: cells.map(cell => cell.speech.trim()).filter(Boolean).join('\n') + '\n',
                html: '<table class="live-gpt-grid" width="100%" border="0" cellspacing="0" cellpadding="0"><tr>' +
                    cells.map(cell => `<td valign="top">${cell.html}</td>`).join('') + '</tr></table>',
                hasBadge: false,
            };
        }
        if (tag === 'pre' || tag === 'code-block' || node.getAttribute('data-markdown-copy') === 'code-block') {
            const text = codeText(node);
            const language = node.getAttribute('data-live-gpt-language');
            const attrs = language ? ` data-live-gpt-language="${escape(language)}"` : '';
            return {text: text + '\n', speech: '\n', html: `<pre${attrs}><code>${escape(text)}</code></pre>`, hasBadge: false};
        }
        const parts = Array.from(node.childNodes, serialize);
        let text = parts.map(part => part.text).join('');
        let speech = parts.map(part => part.speech).join('');
        let html = parts.map(part => part.html).join('');
        let hasBadge = parts.some(part => part.hasBadge);
        if (tag === 'p' && !text.trim() && !html.includes('<br>') && !html.includes('<img ')) return {text: '', speech: '', html: '', hasBadge: false};
        if (tag === 'br' || tag === 'hr') text = speech = '\n';
        else if (tag === 'td' || tag === 'th') { text += '\t'; speech += '\t'; }
        else if (blocks.has(tag) && !node.hasAttribute('data-d-inline')) {
            if (hasBadge) {
                const cleaned = speech
                    .replace(/[ \t]{2,}/g, ' ')
                    .replace(/ +([.,;:!?。，；：！？])/g, '$1')
                    .replace(/^[\s·•—–\-|]+/, '')
                    .replace(/[\s·•—–\-|]+$/, '')
                    .trim();
                if (!cleaned || /^[^.!?。！？\n]{1,40}[:：]$/.test(cleaned)) {
                    speech = '';
                } else {
                    speech = cleaned;
                }
                hasBadge = false;
            }
            text += '\n';
            speech += '\n';
        }
        if (node.matches('[data-d-component="badge"]')) {
            speech = '';
            hasBadge = true;
        } else if (node.matches('[data-d-component="caption"]')) {
            text += '\n';
            speech += '\n';
            html = `<div class="live-gpt-caption">${html}</div>`;
        } else if (tag === 'a' || node.matches('[data-d-component="link"]')) {
            let url;
            try { url = new URL(node.getAttribute('href') || node.getAttribute('data-href') || node.getAttribute('data-url'), element.ownerDocument.baseURI); }
            catch (_) {}
            if (url && ['http:', 'https:'].includes(url.protocol) && !html.includes('<img ')) {
                html = `<a href="${escape(url.href)}" target="_blank" rel="noopener noreferrer">${html}</a>`;
                speech = '';
                hasBadge = true;
            }
        } else if (node.hasAttribute('data-d-default-strong')) {
            html = `<strong>${html}</strong>`;
        } else if (node.hasAttribute('data-d-default-emphasis')) {
            html = `<em>${html}</em>`;
        } else if (allowed.has(tag)) {
            let attrs = '';
            if (tag === 'table') {
                attrs = ' class="live-gpt-table" width="100%" border="0" cellspacing="0" cellpadding="0"';
                speech = '\n';
            }
            if (tag === 'tr' && node.getAttribute('data-live-gpt-last-row') === 'true') {
                attrs = ' class="live-gpt-last-row"';
            }
            if (tag === 'td' || tag === 'th') {
                const align = node.getAttribute('data-live-gpt-align');
                if (['center', 'right'].includes(align || '')) attrs += ` align="${align}"`;
                if (node.getAttribute('data-live-gpt-last-col') === 'true') attrs += ' class="live-gpt-last-col"';
                for (const attr of ['colspan', 'rowspan']) {
                    const value = node.getAttribute(attr);
                    if (/^[1-9][0-9]*$/.test(value || '')) attrs += ` ${attr}="${value}"`;
                }
            }
            if (tag === 'ol' && /^\d+$/.test(node.getAttribute('start') || '')) {
                attrs = ` start="${node.getAttribute('start')}"`;
            }
            html = ['br', 'hr'].includes(tag) ? `<${tag}>` : `<${tag}${attrs}>${html}</${tag}>`;
        }
        if (node.hasAttribute('data-live-gpt-chart-container')) {
            speech = '\n';
            hasBadge = false;
        }
        return {text, speech, html, hasBadge};
    };
    const result = serialize(clone);
    const tidy = value => value.replace(/[ \t]+\n/g, '\n').replace(/\n{3,}/g, '\n\n').trim();
    result.text = tidy(result.text);
    result.speech = tidy(result.speech);
    if (citations.size) {
        result.html += '<p>' + Array.from(citations.values(), ({url, label}) => {
            const info = details.get(url) || {};
            const extra = ['title', 'snippet', 'site'].filter(key => info[key])
                .map(key => ` data-live-gpt-${key}="${escape(info[key].slice(0, 400))}"`).join('');
            return `<a href="${escape(url)}" target="_blank" rel="noopener noreferrer"${extra}>${escape(label)}</a>`;
        }).join(' · ') + '</p>';
    }
    return result;
}
