// Stealth Smart Force Dark Mode — Zero-Flash, Native-Dark-Aware, Media-Preserving Engine
// Never mutates document.documentElement.style.cssText; respects @media (forced-colors: none).
(function () {
    'use strict';
    if (globalThis.__stealthForceDarkBooted) return;
    globalThis.__stealthForceDarkBooted = true;

    const STYLE_ID = 'stealth-force-dark-style-5d4a';
    let adoptedSheet = null;
    let currentCfg = { enabled: false, force: false, style: 'Smart', brightness: 96, contrast: 100, warmth: 0 };
    let currentState = 'off'; // 'off' | 'on' | 'native-dark'
    let bgScanTimer = null;

    function parseRgb(colorStr) {
        if (!colorStr || colorStr === 'transparent') return null;
        const m = colorStr.match(/rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)(?:\s*[,/]\s*([\d.]+))?\s*\)/i);
        if (!m) return null;
        const r = Number(m[1]), g = Number(m[2]), b = Number(m[3]);
        const a = m[4] !== undefined ? Number(m[4]) : 1;
        if (!Number.isFinite(r) || !Number.isFinite(g) || !Number.isFinite(b) || a < 0.15) return null;
        return { r, g, b, a };
    }

    function relativeLuminance(rgb) {
        return (0.2126 * rgb.r + 0.7152 * rgb.g + 0.0722 * rgb.b) / 255;
    }

    function detectNativeDark() {
        try {
            const root = document.documentElement;
            if (!root) return false;
            const prevAttr = root.getAttribute('data-stealth-dark');
            // Temporarily pause filter while sampling true author styles
            if (prevAttr === 'on') root.setAttribute('data-stealth-dark', 'probing');

            try {
                const body = document.body;
                const candidates = [body, root];
                if (body) {
                    const main = body.querySelector('main, #app, #root, [role="main"], ytd-app, .app');
                    if (main) candidates.unshift(main);
                }
                for (const el of candidates) {
                    if (!el) continue;
                    const cs = getComputedStyle(el);
                    const bg = parseRgb(cs.backgroundColor);
                    if (bg) {
                        const lum = relativeLuminance(bg);
                        if (lum < 0.25) return true;
                        if (lum > 0.62) return false;
                    }
                }
                // Check explicit dark theme metadata or class markers when background is transparent/gradient
                const meta = document.querySelector('meta[name="color-scheme"]');
                const metaContent = (meta?.getAttribute('content') || '').toLowerCase();
                if (metaContent === 'dark' || metaContent === 'only dark') return true;

                const rootTheme = (root.getAttribute('data-theme') || root.getAttribute('data-color-mode') || '').toLowerCase();
                if (rootTheme === 'dark' || rootTheme === 'night') {
                    if (body) {
                        const fg = parseRgb(getComputedStyle(body).color);
                        if (fg && relativeLuminance(fg) > 0.65) return true;
                    }
                }
            } finally {
                if (prevAttr === 'on') root.setAttribute('data-stealth-dark', 'on');
            }
        } catch { }
        return false;
    }

    function buildCss(cfg) {
        const isWarm = cfg.style === 'Warm';
        const brightness = Math.max(70, Math.min(115, Number(cfg.brightness) || 96));
        const baseContrast = Math.max(80, Math.min(125, Number(cfg.contrast) || 100));
        const contrast = isWarm ? Math.max(82, baseContrast - 4) : baseContrast;
        const extraWarm = isWarm ? 14 : 0;
        const warmth = Math.max(0, Math.min(55, (Number(cfg.warmth) || 0) + extraWarm));

        const filterParts = [
            'invert(0.92)',
            'hue-rotate(180deg)',
            `brightness(${brightness}%)`,
            `contrast(${contrast}%)`
        ];
        if (warmth > 0) filterParts.push(`sepia(${warmth}%)`);
        const rootFilter = filterParts.join(' ');
        const mediaCounter = warmth > 0
            ? `invert(1) hue-rotate(180deg) brightness(${Math.round(10400 / brightness)}%)`
            : 'invert(1) hue-rotate(180deg)';

        return `@media (forced-colors: none) {
html[data-stealth-dark="on"]:where(:not([data-stealth-reader="on"]):not(:has(#stealth-image-viewer-7b54c4[open])):not(:has(:fullscreen))) {
  filter: ${rootFilter} !important;
  background-color: #ffffff !important;
  min-height: 100%;
  color-scheme: dark !important;
}
html[data-stealth-dark="on"]:where(:not([data-stealth-reader="on"]):not(:has(#stealth-image-viewer-7b54c4[open])):not(:has(:fullscreen))) body {
  background-color: #ffffff;
  min-height: 100vh;
}
html[data-stealth-dark="on"]:where(:not([data-stealth-reader="on"]):not(:has(#stealth-image-viewer-7b54c4[open])):not(:has(:fullscreen))) :where(img, video, canvas, embed, object, [data-stealth-bgimg="1"]) {
  filter: ${mediaCounter} !important;
}
html[data-stealth-dark="on"] [data-stealth-bgimg="1"] img,
html[data-stealth-dark="on"] [data-stealth-bgimg="1"] video,
html[data-stealth-dark="on"] [data-stealth-bgimg="1"] canvas,
html[data-stealth-dark="on"] svg img {
  filter: none !important;
}
}`;
    }

    function applyStyle(cssText) {
        try {
            if (adoptedSheet && document.adoptedStyleSheets) {
                document.adoptedStyleSheets = document.adoptedStyleSheets.filter(s => s !== adoptedSheet);
                adoptedSheet = null;
            }
            const old = document.getElementById(STYLE_ID);
            if (old) old.remove();
            if (!cssText) return;

            if (typeof CSSStyleSheet !== 'undefined' && 'adoptedStyleSheets' in document) {
                try {
                    const sheet = new CSSStyleSheet();
                    sheet.replaceSync(cssText);
                    document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
                    adoptedSheet = sheet;
                    return;
                } catch { }
            }

            const style = document.createElement('style');
            style.id = STYLE_ID;
            style.textContent = cssText;
            (document.head || document.documentElement).appendChild(style);
        } catch { }
    }

    function tagPhotoBackgrounds() {
        if (currentState !== 'on' || !document.body) return;
        try {
            const nodes = document.body.querySelectorAll('[style*="background"], .avatar, .thumb, .thumbnail, .poster, .cover, .photo, .banner-img');
            const toTag = [];
            let count = 0;
            const maxW = window.innerWidth * 0.92;
            for (const el of nodes) {
                if (++count > 160) break;
                if (el.hasAttribute('data-stealth-bgimg')) continue;
                const bg = getComputedStyle(el).backgroundImage;
                if (!bg || bg === 'none' || !bg.includes('url(')) continue;
                const textLen = (el.textContent || '').trim().length;
                if (textLen > 24) continue;
                const rect = el.getBoundingClientRect();
                if (rect.width >= 24 && rect.height >= 24 && rect.width <= maxW) {
                    toTag.push(el);
                }
            }
            for (const el of toTag) el.setAttribute('data-stealth-bgimg', '1');
        } catch { }
    }

    function clearPhotoTags() {
        try {
            document.querySelectorAll('[data-stealth-bgimg]').forEach(el => el.removeAttribute('data-stealth-bgimg'));
        } catch { }
    }

    function evaluateAndApply() {
        const root = document.documentElement;
        if (!root) return currentState;

        if (!currentCfg.enabled) {
            currentState = 'off';
            root.removeAttribute('data-stealth-dark');
            applyStyle('');
            clearPhotoTags();
            return currentState;
        }

        // In Smart (non-forced) mode, defer until DOM is ready so native-dark sites never flash inverted.
        if (!currentCfg.force && document.readyState === 'loading') {
            return currentState;
        }

        const isNativeDark = !currentCfg.force && detectNativeDark();
        if (isNativeDark) {
            currentState = 'native-dark';
            root.setAttribute('data-stealth-dark', 'native-dark');
            applyStyle('');
            clearPhotoTags();
            return currentState;
        }

        currentState = 'on';
        applyStyle(buildCss(currentCfg));
        root.setAttribute('data-stealth-dark', 'on');
        if (bgScanTimer) clearTimeout(bgScanTimer);
        if (typeof requestIdleCallback === 'function') {
            bgScanTimer = setTimeout(() => requestIdleCallback(tagPhotoBackgrounds, { timeout: 350 }), 80);
        } else {
            bgScanTimer = setTimeout(tagPhotoBackgrounds, 120);
        }
        return currentState;
    }

    globalThis.__stealthForceDark = {
        configure: function (cfg) {
            currentCfg = Object.assign({ enabled: false, force: false, style: 'Smart', brightness: 96, contrast: 100, warmth: 0 }, cfg || {});
            const state = evaluateAndApply();
            if (currentCfg.enabled && !currentCfg.force && document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', () => evaluateAndApply(), { once: true });
                window.addEventListener('load', () => setTimeout(evaluateAndApply, 350), { once: true });
            }
            return { state, forced: !!currentCfg.force };
        },
        getStatus: function () {
            return { state: currentState, forced: !!currentCfg.force, enabled: !!currentCfg.enabled };
        }
    };
})();
