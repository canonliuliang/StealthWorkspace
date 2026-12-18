(function openImageViewer(startSource, motion, saveTicket) {
    'use strict';
    const rootId = 'stealth-image-viewer-7b54c4';
    globalThis.__stealthFinishReaderClose?.();
    const existing = document.getElementById(rootId);
    if (existing) { existing.focus(); return { status: 'already-open' }; }
    if (!document.body || typeof HTMLDialogElement === 'undefined') return { status: 'unavailable' };

    const seen = new Set();
    const pictures = [];
    const resolveImageSource = image => {
        const current = image.currentSrc || image.getAttribute('src') || '';
        // Lazy galleries commonly keep a 1px placeholder while the real URL is
        // in a data attribute. Resolve only a declared source, and load only the
        // image selected by the reader. Leave every page element untouched.
        const placeholder = !current || image.naturalWidth <= 2 && image.naturalHeight <= 2;
        const candidates = placeholder
            ? ['data-src', 'data-original', 'data-lazy-src'].map(name => image.getAttribute(name)).concat(current)
            : [current];
        for (const candidate of candidates) {
            if (!candidate) continue;
            try {
                const url = new URL(candidate, document.baseURI);
                if (/^(https?:|blob:|data:image\/)/i.test(url.href)) return url.href;
            } catch { }
        }
        return '';
    };
    function* pageImages(root) {
        const walkers = [document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT)];
        while (walkers.length) {
            const element = walkers[walkers.length - 1].nextNode();
            if (!element) { walkers.pop(); continue; }
            if (element instanceof HTMLImageElement) yield element;
            if (element.shadowRoot) walkers.push(document.createTreeWalker(element.shadowRoot, NodeFilter.SHOW_ELEMENT));
        }
    }
    for (const image of pageImages(document)) {
        const source = resolveImageSource(image);
        if (!source || seen.has(source)) continue;
        const box = image.getBoundingClientRect();
        const substantial = image.naturalWidth >= 80 && image.naturalHeight >= 80 || box.width >= 120 && box.height >= 120 ||
            Number(image.getAttribute('width')) >= 120 && Number(image.getAttribute('height')) >= 120;
        if (source !== startSource && image.currentSrc !== startSource && !substantial) continue;
        seen.add(source);
        const visibleArea = Math.max(0, Math.min(innerWidth, box.right) - Math.max(0, box.left)) *
            Math.max(0, Math.min(innerHeight, box.bottom) - Math.max(0, box.top));
        pictures.push({ element: image, source, title: image.alt || image.title || '', visibleArea,
            requested: source === startSource || image.currentSrc === startSource });
        if (pictures.length >= 2000) break;
    }
    if (startSource && !pictures.some(p => p.requested)) {
        try {
            const url = new URL(startSource, document.baseURI);
            if (/^(https?:|blob:|data:image\/)/i.test(url.href) && !seen.has(url.href)) {
                seen.add(url.href);
                pictures.unshift({
                    element: null,
                    source: url.href,
                    title: '',
                    visibleArea: 0,
                    requested: true
                });
            }
        } catch { }
    }
    if (!pictures.length) return { status: 'empty' };

    const previousFocus = document.activeElement;
    const pageStyle = document.documentElement.style;
    const scrollPosition = { x: window.scrollX, y: window.scrollY };
    const originalOverflow = ['overflow-x', 'overflow-y'].map(name => ({ name, value: pageStyle.getPropertyValue(name), priority: pageStyle.getPropertyPriority(name) }));
    const restorePageScroll = () => {
        for (const item of originalOverflow) {
            if (pageStyle.getPropertyValue(item.name) !== 'hidden' || pageStyle.getPropertyPriority(item.name) !== 'important') continue;
            if (item.value) pageStyle.setProperty(item.name, item.value, item.priority); else pageStyle.removeProperty(item.name);
        }
        window.scrollTo(scrollPosition.x, scrollPosition.y);
    };
    const lifetime = new AbortController();
    const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
    const animate = (node, frames, duration, exiting = false) => {
        if (!motion || reducedMotion.matches || typeof node.animate !== 'function') return;
        node.getAnimations().forEach(animation => animation.cancel());
        return node.animate(frames, { duration, easing: exiting ? motion.exitEase : motion.enterEase });
    };
    const listen = (element, name, action, options = {}) => element.addEventListener(name, action, { ...options, signal: lifetime.signal });
    const create = (tag, css, parent) => {
        const node = document.createElement(tag);
        node.style.cssText = css;
        if (parent) parent.append(node);
        return node;
    };
    const dialog = create('dialog', 'all:initial;display:block;position:fixed;inset:0;margin:0;width:100vw;height:100dvh;max-width:none;max-height:none;box-sizing:border-box;border:0;padding:0;color:CanvasText;background:Canvas;font:14px/22px "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", sans-serif;color-scheme:light dark;overflow:hidden;');
    dialog.id = rootId;
    dialog.tabIndex = -1;
    dialog.setAttribute('aria-label', '网页图片阅读器');
    const shadowHost = create('div', 'display:block;width:100%;height:100%;', dialog);
    const shadow = shadowHost.attachShadow({ mode: 'closed' });
    globalThis.__stealthReaderShadow = shadow;
    const sheet = new CSSStyleSheet();
    sheet.replaceSync(`
        :host {
            --canvas: light-dark(#F8FBFA, #0C1715);
            --surface: light-dark(#FFFFFF, #152622);
            --text: light-dark(#152622, #F0F5F4);
            --muted: light-dark(#48635D, #A7BAB6);
            --line: light-dark(#E3EBE9, #263D37);
            --brand: light-dark(#07634F, #91E5CD);
            --hover: light-dark(#E1F8F1, #06261F);
        }
        button { font: inherit; line-height: 20px; color: inherit; background: transparent; border: 1px solid transparent;
            border-radius: 8px; min-width: 36px; min-height: 36px; padding: 6px 10px; cursor: pointer; flex: none; box-sizing: border-box; }
        button:hover:enabled { background: var(--hover); }
        button[aria-pressed="true"] { color: var(--brand); border-color: var(--brand); }
        :focus-visible { outline: 2px solid var(--brand); outline-offset: -3px; }
        @media (forced-colors: active) {
            :host { --canvas: Canvas; --surface: ButtonFace; --text: CanvasText; --muted: CanvasText; --line: ButtonText; --brand: Highlight; --hover: ButtonFace; }
            button { border-color: ButtonText; }
            button:disabled { color: GrayText; }
            button[aria-pressed="true"] { border-color: Highlight; }
        }
    `);
    shadow.adoptedStyleSheets = [sheet];
    const shell = create('div', 'height:100%;color:var(--text);background:var(--canvas);display:grid;grid-template-rows:auto minmax(0,1fr) auto;box-sizing:border-box;', shadow);
    const bar = create('div', 'display:flex;align-items:center;flex-wrap:wrap;gap:6px;padding:8px 12px;border-bottom:1px solid var(--line);background:var(--surface);box-sizing:border-box;', shell);
    const title = create('div', 'flex:1 1 130px;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-weight:600;padding:0 8px;', bar);
    title.textContent = '图片阅读';
    const button = (text, label, action, parent = bar) => {
        const node = create('button', '', parent);
        node.type = 'button'; node.textContent = text; node.title = label; node.setAttribute('aria-label', label);
        listen(node, 'click', action);
        return node;
    };
    const viewport = create('div', 'position:relative;min-height:0;overflow:auto;overscroll-behavior:contain;scrollbar-gutter:stable both-edges;', shell);
    viewport.tabIndex = 0;
    viewport.setAttribute('aria-label', '图片内容；左右键切换，滚动查看长图');
    const canvas = create('div', 'display:flex;min-height:100%;min-width:100%;width:max-content;align-items:flex-start;justify-content:center;box-sizing:border-box;padding:16px;', viewport);
    const frame = create('div', 'position:relative;flex:none;');
    const footer = create('div', 'display:flex;align-items:center;justify-content:center;gap:12px;padding:6px 12px;min-height:34px;border-top:1px solid var(--line);background:var(--surface);box-sizing:border-box;', shell);
    const previous = button('‹', '上一张（左方向键）', () => move(-1), footer);
    previous.style.fontSize = '26px';
    const counter = create('span', 'min-width:75px;text-align:center;font-family:"Cascadia Mono", Consolas, Menlo, "Microsoft YaHei UI", monospace;font-variant-numeric:tabular-nums;', footer);
    counter.setAttribute('aria-live', 'polite');
    const next = button('›', '下一张（右方向键）', () => move(1), footer);
    next.style.fontSize = '26px';
    const status = create('span', 'max-width:45vw;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--muted);font-size:13px;', footer);
    status.setAttribute('role', 'status');

    let index = pictures.findIndex(picture => picture.requested);
    if (index < 0) index = pictures.reduce((best, picture, at) => picture.visibleArea > pictures[best].visibleArea ? at : best, 0);
    let mode = 'fit', chosenMode = null, scale = 1, currentImage = null, displayedImage = null, disposed = false, drag = null;
    let angle = 0, ownsFullScreen = false;
    const fit = button('适合窗口', '适合窗口（0）', () => setMode('fit'));
    const width = button('按宽度', '按窗口宽度阅读长图（W）', () => setMode('width'));
    button('−', '缩小（−）', () => zoom(1 / 1.25));
    const zoomLabel = button('100%', '原始尺寸（1）', () => setMode('original'));
    zoomLabel.style.minWidth = '64px';
    button('+', '放大（+）', () => zoom(1.25));
    button('旋转', '顺时针旋转 90°（R）', rotate);
    const fullScreen = button('全屏', '切换全屏（F）', toggleFullScreen);
    fullScreen.disabled = !document.fullscreenEnabled;
    listen(document, 'fullscreenchange', () => {
        if (!document.fullscreenElement) ownsFullScreen = false;
        fullScreen.setAttribute('aria-pressed', String(!!document.fullscreenElement));
    });
    const save = button('加密保存', '加密保存到媒体库', event => {
        if (!event.isTrusted || !displayedImage || displayedImage !== currentImage || !saveTicket) return;
        let preview = '';
        try {
            const canvas = document.createElement('canvas');
            const scale = Math.min(1, 200 / Math.max(currentImage.naturalWidth, currentImage.naturalHeight));
            canvas.width = Math.max(1, Math.round(currentImage.naturalWidth * scale));
            canvas.height = Math.max(1, Math.round(currentImage.naturalHeight * scale));
            canvas.getContext('2d').drawImage(currentImage, 0, 0, canvas.width, canvas.height);
            preview = canvas.toDataURL('image/jpeg', .7).split(',')[1];
        } catch { /* Cross-origin images still show their source in the native dialog. */ }
        globalThis.stealthSaveImage(JSON.stringify({ ticket: saveTicket, url: pictures[index].source, preview }));
    });
    const close = button('×', '关闭阅读器（Esc）', closeViewer);
    close.style.fontSize = '24px';

    function enable(node, enabled) { node.disabled = !enabled; node.style.opacity = enabled ? '1' : '.3'; node.style.cursor = enabled ? 'pointer' : 'default'; }
    function layout() {
        if (!currentImage || !currentImage.naturalWidth || disposed) return;
        const availableWidth = Math.max(1, viewport.clientWidth - 32), availableHeight = Math.max(1, viewport.clientHeight - 32);
        const sideways = angle % 180 !== 0;
        const pixelWidth = sideways ? currentImage.naturalHeight : currentImage.naturalWidth;
        const pixelHeight = sideways ? currentImage.naturalWidth : currentImage.naturalHeight;
        if (mode === 'fit') scale = Math.min(1, availableWidth / pixelWidth, availableHeight / pixelHeight);
        else if (mode === 'width') scale = availableWidth / pixelWidth;
        else if (mode === 'original') scale = 1;
        frame.style.width = Math.round(pixelWidth * scale) + 'px';
        frame.style.height = Math.round(pixelHeight * scale) + 'px';
        currentImage.style.width = Math.round(currentImage.naturalWidth * scale) + 'px';
        currentImage.style.height = Math.round(currentImage.naturalHeight * scale) + 'px';
        currentImage.style.transform = 'translate(-50%, -50%) rotate(' + angle + 'deg)';
        canvas.style.alignItems = pixelHeight * scale <= availableHeight ? 'center' : 'flex-start';
        currentImage.style.cursor = pixelWidth * scale > availableWidth || pixelHeight * scale > availableHeight ? 'grab' : 'default';
        zoomLabel.textContent = Math.round(scale * 100) + '%';
        fit.setAttribute('aria-pressed', String(mode === 'fit')); width.setAttribute('aria-pressed', String(mode === 'width'));
        zoomLabel.setAttribute('aria-pressed', String(mode === 'original'));
    }
    function rotate() {
        if (!displayedImage || displayedImage !== currentImage) return;
        angle = (angle + 90) % 360;
        layout(); viewport.scrollTo(0, 0);
    }
    async function toggleFullScreen() {
        if (!document.fullscreenEnabled) return;
        try {
            if (document.fullscreenElement) await document.exitFullscreen();
            else {
                await document.documentElement.requestFullscreen();
                ownsFullScreen = true;
                if (disposed && document.fullscreenElement) await document.exitFullscreen();
            }
        } catch { if (!disposed) status.textContent = '当前网页无法切换全屏'; }
    }
    function setMode(value) { chosenMode = mode = value; layout(); viewport.scrollTo(0, 0); }
    function zoom(multiplier) {
        const oldScale = scale;
        const centerX = viewport.scrollLeft + viewport.clientWidth / 2;
        const centerY = viewport.scrollTop + viewport.clientHeight / 2;
        chosenMode = mode = 'manual'; scale = Math.max(.05, Math.min(8, scale * multiplier)); layout();
        viewport.scrollTo(centerX * scale / oldScale - viewport.clientWidth / 2, centerY * scale / oldScale - viewport.clientHeight / 2);
    }
    function render(direction = 0) {
        angle = 0;
        if (currentImage && currentImage !== displayedImage) releaseImage(currentImage);
        // Keep the previous decoded frame until the new one is ready. There are
        // at most two reader images, and no speculative network prefetching.
        if (!displayedImage) canvas.replaceChildren();
        const picture = pictures[index];
        const image = create('img', 'display:block;position:absolute;left:50%;top:50%;max-width:none;max-height:none;object-fit:contain;user-select:none;');
        currentImage = image; image.alt = picture.title || ('图片 ' + (index + 1)); image.draggable = false;
        image.decoding = 'async'; image.loading = 'eager'; image.referrerPolicy = picture.element?.referrerPolicy ?? 'no-referrer';
        if (picture.element?.crossOrigin != null) image.crossOrigin = picture.element.crossOrigin;
        let decoding = false;
        image.onload = async () => {
            if (image !== currentImage || disposed || decoding) return;
            decoding = true;
            try { await image.decode(); } catch { /* A loaded image may still be drawn. */ }
            if (image !== currentImage || disposed) return;
            if (displayedImage && displayedImage !== image) releaseImage(displayedImage);
            displayedImage = image; frame.replaceChildren(image); canvas.replaceChildren(frame);
            enable(save, true);
            status.textContent = image.naturalWidth + ' × ' + image.naturalHeight;
            // Long strips should be readable on first open, not a miniature
            // column. An explicit user choice remains in force while switching.
            if (!chosenMode) mode = image.naturalHeight / image.naturalWidth >= 2 ? 'width' : 'fit';
            layout(); viewport.scrollTo(0, 0);
            animate(frame, [{ opacity: 0, transform: 'translateX(' + Math.sign(direction) * 12 + 'px)' },
                { opacity: 1, transform: 'none' }], motion?.step);
        };
        image.onerror = () => {
            if (image !== currentImage || disposed) return;
            if (displayedImage) releaseImage(displayedImage);
            displayedImage = null; canvas.replaceChildren();
            canvas.style.alignItems = 'center';
            const message = create('div', 'display:flex;flex-direction:column;align-items:center;gap:14px;padding:32px;text-align:center;', canvas);
            create('span', 'color:var(--muted);', message).textContent = '此图片暂时无法显示';
            const retry = button('重试', '重新加载此图片', () => render(), message);
            retry.style.borderColor = 'var(--line)';
            status.textContent = '图片加载失败，可重试或切换其他图片';
        };
        status.textContent = '正在加载第 ' + (index + 1) + ' 张图片…';
        enable(save, false);
        counter.textContent = (index + 1) + ' / ' + pictures.length;
        title.textContent = picture.title || '图片阅读'; title.title = picture.title;
        enable(previous, index > 0); enable(next, index < pictures.length - 1);
        image.src = picture.source;
        viewport.scrollTo(0, 0);
        if (image.complete && image.naturalWidth) image.onload();
    }
    function releaseImage(image) { image.onload = image.onerror = null; image.getAnimations().forEach(animation => animation.cancel()); image.removeAttribute('src'); }
    function move(offset) { const target = Math.max(0, Math.min(pictures.length - 1, index + offset)); if (target !== index) { index = target; render(offset); } }
    function closeViewer() {
        if (disposed) return; disposed = true;
        lifetime.abort(); resize.disconnect();
        if (ownsFullScreen && document.fullscreenElement) document.exitFullscreen().catch(() => {});
        const finish = () => {
            if (!dialog.isConnected) return;
            if (currentImage) releaseImage(currentImage);
            if (displayedImage && displayedImage !== currentImage) releaseImage(displayedImage);
            delete globalThis.__stealthReaderShadow;
            delete globalThis.__stealthFinishReaderClose;
            dialog.close(); dialog.remove(); restorePageScroll();
            if (previousFocus?.isConnected) previousFocus.focus?.({ preventScroll: true });
        };
        globalThis.__stealthFinishReaderClose = finish;
        const exit = animate(shadowHost, [{ opacity: getComputedStyle(shadowHost).opacity, transform: getComputedStyle(shadowHost).transform },
            { opacity: 0, transform: 'translateY(6px)' }], motion?.dismiss, true);
        if (exit) exit.finished.then(finish, finish);
        else finish();
    }
    listen(reducedMotion, 'change', event => {
        if (event.matches) {
            for (const animation of [...shadowHost.getAnimations(), ...shadow.getAnimations()]) animation.finish();
        }
    });
    listen(dialog, 'cancel', event => { event.preventDefault(); closeViewer(); });
    listen(dialog, 'keydown', event => {
        if (event.ctrlKey || event.altKey || event.metaKey) return;
        let handled = true;
        switch (event.key) {
            case 'PageUp': case 'ArrowLeft': move(-1); break;
            case 'PageDown': case 'ArrowRight': move(1); break;
            case 'Home': move(-index); break;
            case 'End': move(pictures.length - 1 - index); break;
            case '+': case '=': zoom(1.25); break;
            case '-': zoom(1 / 1.25); break;
            case '0': setMode('fit'); break;
            case '1': setMode('original'); break;
            case 'w': case 'W': setMode('width'); break;
            case 'r': case 'R': rotate(); break;
            case 'f': case 'F': toggleFullScreen(); break;
            case 'Escape':
                if (ownsFullScreen && document.fullscreenElement) toggleFullScreen();
                else closeViewer();
                break;
            case 'ArrowDown': viewport.scrollBy(0, 48); break;
            case 'ArrowUp': viewport.scrollBy(0, -48); break;
            case ' ':
                // From the dialog, a key pressed inside the closed shadow root
                // is retargeted to its host. Let the focused toolbar button activate.
                if (shadow.activeElement instanceof HTMLButtonElement) handled = false;
                else viewport.scrollBy(0, viewport.clientHeight * .9 * (event.shiftKey ? -1 : 1));
                break;
            default: handled = false;
        }
        if (handled) { event.preventDefault(); event.stopImmediatePropagation(); }
    }, { capture: true });
    listen(viewport, 'dblclick', () => setMode(mode === 'original' ? 'fit' : 'original'));
    listen(viewport, 'wheel', event => { if (!event.ctrlKey) return; event.preventDefault(); zoom(event.deltaY < 0 ? 1.1 : 1 / 1.1); }, { passive: false });
    listen(viewport, 'pointerdown', event => {
        if (event.button !== 0 || event.pointerType !== 'mouse' || event.target !== displayedImage ||
            viewport.scrollWidth <= viewport.clientWidth && viewport.scrollHeight <= viewport.clientHeight) return;
        drag = { id: event.pointerId, x: event.clientX, y: event.clientY, left: viewport.scrollLeft, top: viewport.scrollTop };
        viewport.setPointerCapture(event.pointerId); displayedImage.style.cursor = 'grabbing';
        viewport.focus({ preventScroll: true });
    });
    listen(viewport, 'pointermove', event => {
        if (!drag || event.pointerId !== drag.id) return;
        viewport.scrollTo(drag.left + drag.x - event.clientX, drag.top + drag.y - event.clientY);
        event.preventDefault();
    });
    const stopDrag = () => { drag = null; layout(); };
    listen(viewport, 'lostpointercapture', stopDrag);
    listen(viewport, 'pointerup', event => { if (drag?.id === event.pointerId) { viewport.releasePointerCapture(event.pointerId); stopDrag(); } });
    const resize = new ResizeObserver(layout);
    pageStyle.setProperty('overflow', 'hidden', 'important');
    document.body.append(dialog);
    try { dialog.showModal(); } catch { lifetime.abort(); dialog.remove(); restorePageScroll(); return { status: 'unavailable' }; }
    resize.observe(viewport); render(); viewport.focus({ preventScroll: true });
    animate(shadowHost, [{ opacity: 0, transform: 'translateY(8px)' }, { opacity: 1, transform: 'none' }], motion?.step);
    return { status: 'opened', count: pictures.length, index };
})
