// Stealth Epic Ad Blocker — Runtime Scriptlets, Cosmetic Sweeper & Interactive Element Picker
(function () {
    'use strict';
    if (globalThis.__stealthAdBlockBooted) return;
    globalThis.__stealthAdBlockBooted = true;

    const STYLE_ID = 'stealth-ab-cosmetic-style-7c21';
    const PICKER_OVERLAY_ID = 'stealth-ab-picker-overlay-7c21';
    const PICKER_BANNER_ID = 'stealth-ab-picker-banner-7c21';

    let hiddenCount = 0;
    let observer = null;
    let scanTimer = null;
    let adoptedSheet = null;
    let activeConfig = { enabled: false, annoyances: false, aggressive: false, css: '' };

    // --- 1. Anti-Adblock Surrogates (Main-world neutralizers, zero breakage) ---
    function installSurrogates() {
        try {
            if (!('canRunAds' in globalThis)) {
                Object.defineProperty(globalThis, 'canRunAds', { value: true, writable: false, configurable: true });
            }
            if (!('isAdBlockActive' in globalThis)) {
                Object.defineProperty(globalThis, 'isAdBlockActive', { value: false, writable: false, configurable: true });
            }
            if (!('adblock' in globalThis)) {
                Object.defineProperty(globalThis, 'adblock', { value: false, writable: true, configurable: true });
            }
            const noopAdBlock = {
                on: function (detected, fn) { if (detected === false && typeof fn === 'function') setTimeout(fn, 0); return this; },
                onDetected: function () { return this; },
                onNotDetected: function (fn) { if (typeof fn === 'function') setTimeout(fn, 0); return this; },
                check: function () { return false; },
                setOption: function () { return this; }
            };
            for (const name of ['blockAdBlock', 'fuckAdBlock', 'sniffAdBlock']) {
                if (!(name in globalThis)) {
                    Object.defineProperty(globalThis, name, { value: noopAdBlock, writable: true, configurable: true });
                }
            }
            if (!globalThis.adsbygoogle) {
                const stub = [];
                stub.loaded = true;
                stub.push = function () { return 0; };
                globalThis.adsbygoogle = stub;
            }
        } catch { }
    }

    function installBeaconGuard() {
        try {
            if (typeof navigator === 'undefined' || typeof navigator.sendBeacon !== 'function') return;
            if (navigator.sendBeacon.__stealthWrapped) return;
            const orig = navigator.sendBeacon.bind(navigator);
            const trackerRe = /(?:doubleclick\.net|google-analytics\.com|googlesyndication\.com|hm\.baidu\.com|cnzz\.com|mmstat\.com|umeng\.com|gdt\.qq\.com|btrace\.qq\.com|beacon\.qq\.com|hotjar\.com|clarity\.ms|scorecardresearch\.com|mixpanel\.com|amplitude\.com|segment\.io|sensorsdata\.cn|growingio\.com|\/beacon\/collect|\/tracking\/pixel)/i;
            const wrapped = function (url, data) {
                if (activeConfig.enabled && typeof url === 'string' && trackerRe.test(url)) {
                    return true;
                }
                return orig(url, data);
            };
            wrapped.__stealthWrapped = true;
            navigator.sendBeacon = wrapped;
        } catch { }
    }

    // --- 2. CSP-Safe Cosmetic CSS Injection ---
    function applyCosmeticCss(cssText) {
        try {
            // Clean previous adopted sheet
            if (adoptedSheet && document.adoptedStyleSheets) {
                document.adoptedStyleSheets = document.adoptedStyleSheets.filter(s => s !== adoptedSheet);
                adoptedSheet = null;
            }
            const prev = document.getElementById(STYLE_ID);
            if (prev) prev.remove();
            if (!cssText) return;

            // Prefer adoptedStyleSheets (works even under strict style-src 'none' CSP)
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

    // --- 3. Dynamic Procedural Ad & Annoyance Sweeper (Throttled, Zero Jank) ---
    const AD_BADGE_EXACT = new Set(['广告', '推广', '商业推广', 'Sponsored', 'Advertisement', 'Ad', 'Promoted']);
    const ANNOYANCE_OVERLAY_RE = /(?:cookie[-_\s]?(?:banner|consent|modal|notice|popup)|gdpr[-_\s]?(?:banner|modal|overlay)|adblock[-_\s]?(?:modal|overlay|wall|detect|notice)|onetrust|cookiebot|qc-cmp|didomi|fc-consent|sp_message|usercentrics|iubenda|admiral)/i;

    function sweepDynamicAds() {
        if (!activeConfig.enabled || !document.body) return;
        let newlyHidden = 0;

        try {
            // A. Collapse empty ad iframes or ad-labeled containers
            const iframes = document.querySelectorAll('iframe:not([data-stealth-ab-hidden])');
            for (const f of iframes) {
                const src = (f.getAttribute('src') || '') + ' ' + (f.id || '') + ' ' + (f.name || '');
                if (/(?:doubleclick|googlesyndication|google_ads|pos\.baidu|cpro\.baidu|gdt\.qq|taboola|outbrain|exoclick|juicyads|adsterra|mgid|popads|ad_iframe|ad-iframe|ad-frame|ad_frame|adserver|pagead|adsbox)/i.test(src)) {
                    f.setAttribute('data-stealth-ab-hidden', '1');
                    f.style.setProperty('display', 'none', 'important');
                    newlyHidden++;
                }
            }

            // A2. YouTube video ad auto-skip & overlay close (zero impact on other domains)
            if (location.hostname === 'www.youtube.com' || location.hostname === 'm.youtube.com' || location.hostname === 'youtube.com') {
                const skipBtn = document.querySelector('.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern');
                if (skipBtn && typeof skipBtn.click === 'function') {
                    skipBtn.click();
                    newlyHidden++;
                }
                const closeOverlay = document.querySelector('.ytp-ad-overlay-close-button');
                if (closeOverlay && typeof closeOverlay.click === 'function') {
                    closeOverlay.click();
                    newlyHidden++;
                }
                const player = document.querySelector('.html5-video-player.ad-showing');
                if (player) {
                    const video = player.querySelector('video');
                    if (video && Number.isFinite(video.duration) && video.duration > 0 && video.duration < 180) {
                        video.muted = true;
                        try { video.currentTime = video.duration; } catch { }
                    }
                }
            }

            // A3. Open Shadow-DOM ad slot sweeper (capped for zero jank)
            const shadowHosts = document.querySelectorAll('shreddit-ad-post, ytd-ad-slot-renderer, [data-ad-slot]');
            let shadowChecked = 0;
            for (const host of shadowHosts) {
                if (++shadowChecked > 40) break;
                if (!host.hasAttribute('data-stealth-ab-hidden')) {
                    host.setAttribute('data-stealth-ab-hidden', '1');
                    host.style.setProperty('display', 'none', 'important');
                    newlyHidden++;
                }
            }

            // B. Aggressive sponsored card & floating corner ad sweeper
            if (activeConfig.aggressive) {
                const badges = document.querySelectorAll('span, a, div, small, label');
                let scanned = 0;
                for (const el of badges) {
                    if (++scanned > 600) break;
                    if (el.children.length > 0 || el.hasAttribute('data-stealth-ab-hidden')) continue;
                    const txt = (el.textContent || '').trim();
                    if (txt.length === 0 || txt.length > 16 || !AD_BADGE_EXACT.has(txt)) continue;
                    // Walk up to find a bounded card container (never hide large main containers!)
                    let card = el.parentElement;
                    for (let depth = 0; depth < 4 && card && card !== document.body; depth++) {
                        const rect = card.getBoundingClientRect();
                        if (rect.height > 40 && rect.height < 420 && rect.width > 120 && rect.width < window.innerWidth * 0.96) {
                            const cls = (card.className && typeof card.className === 'string' ? card.className : '') + ' ' + (card.id || '');
                            if (/(?:ad|sponsor|promo|feed|card|item|banner|tuiguang|commercial)/i.test(cls) || card.tagName === 'ARTICLE' || card.tagName === 'ASIDE') {
                                if (!card.hasAttribute('data-stealth-ab-hidden')) {
                                    card.setAttribute('data-stealth-ab-hidden', '1');
                                    card.style.setProperty('display', 'none', 'important');
                                    newlyHidden++;
                                }
                                break;
                            }
                        }
                        card = card.parentElement;
                    }
                }
            }

            // C. Annoyance overlay + scroll-lock recovery (also recovers scroll locks left by static-CSS hidden CMPs)
            if (activeConfig.annoyances) {
                const fixedNodes = document.querySelectorAll('div, section, aside');
                let fixedChecked = 0;
                let detectedAnnoyance = false;
                for (const el of fixedNodes) {
                    if (++fixedChecked > 280) break;
                    if (el.id && el.id.startsWith('stealth-')) continue;
                    const idClass = (el.id || '') + ' ' + (typeof el.className === 'string' ? el.className : '');
                    if (!ANNOYANCE_OVERLAY_RE.test(idClass)) continue;
                    detectedAnnoyance = true;
                    if (el.hasAttribute('data-stealth-ab-hidden')) continue;
                    const cs = getComputedStyle(el);
                    if (cs.display === 'none' || cs.position === 'fixed' || cs.position === 'sticky' || Number(cs.zIndex) >= 100) {
                        el.setAttribute('data-stealth-ab-hidden', '1');
                        el.style.setProperty('display', 'none', 'important');
                        newlyHidden++;
                    }
                }
                if (detectedAnnoyance && !document.documentElement.hasAttribute('data-stealth-reader')) {
                    if (getComputedStyle(document.body).overflow === 'hidden')
                        document.body.style.setProperty('overflow', 'auto', 'important');
                }
            }

            if (newlyHidden > 0) hiddenCount += newlyHidden;
        } catch { }
    }

    function scheduleSweep() {
        if (scanTimer || !activeConfig.enabled) return;
        scanTimer = setTimeout(() => {
            scanTimer = null;
            sweepDynamicAds();
        }, 220);
    }

    function startObserver() {
        if (observer || !activeConfig.enabled) return;
        try {
            observer = new MutationObserver(mutations => {
                for (const m of mutations) {
                    if (m.addedNodes && m.addedNodes.length > 0) {
                        scheduleSweep();
                        return;
                    }
                }
            });
            const target = document.documentElement || document;
            observer.observe(target, { childList: true, subtree: true });
        } catch { }
    }

    function stopObserver() {
        if (observer) { try { observer.disconnect(); } catch { } observer = null; }
        if (scanTimer) { clearTimeout(scanTimer); scanTimer = null; }
    }

    // --- 4. Interactive Element Picker (Zapper) ---
    let pickerActive = false;
    let pickerTarget = null;
    let pickerOverlay = null;
    let pickerBanner = null;

    function buildStableSelector(el) {
        if (!el || el === document.body || el === document.documentElement) return '';
        if (el.id && /^[A-Za-z][A-Za-z0-9_-]{1,60}$/.test(el.id)) {
            return '#' + CSS.escape(el.id);
        }
        const tag = el.tagName.toLowerCase();
        if (typeof el.className === 'string' && el.className.trim()) {
            const classes = el.className.trim().split(/\s+/)
                .filter(c => /^[A-Za-z_-][A-Za-z0-9_-]{1,48}$/.test(c) && !/^(active|open|show|visible|hover|focus)$/i.test(c))
                .slice(0, 3);
            if (classes.length > 0) {
                const sel = tag + '.' + classes.map(c => CSS.escape(c)).join('.');
                if (document.querySelectorAll(sel).length <= 6) return sel;
            }
        }
        // Build short ancestor path
        const parts = [];
        let cur = el;
        for (let depth = 0; depth < 4 && cur && cur !== document.body && cur !== document.documentElement; depth++) {
            let part = cur.tagName.toLowerCase();
            if (cur.id && /^[A-Za-z][A-Za-z0-9_-]{1,60}$/.test(cur.id)) {
                parts.unshift('#' + CSS.escape(cur.id));
                break;
            }
            const parent = cur.parentElement;
            if (parent) {
                const siblings = Array.from(parent.children).filter(c => c.tagName === cur.tagName);
                if (siblings.length > 1) {
                    const idx = siblings.indexOf(cur) + 1;
                    part += `:nth-of-type(${idx})`;
                }
            }
            parts.unshift(part);
            cur = parent;
        }
        return parts.join(' > ');
    }

    function pickerMove(e) {
        if (!pickerActive) return;
        const el = document.elementFromPoint(e.clientX, e.clientY);
        if (!el || el === pickerOverlay || el === pickerBanner || (pickerBanner && pickerBanner.contains(el)) || el === document.documentElement || el === document.body) {
            return;
        }
        pickerTarget = el;
        const rect = el.getBoundingClientRect();
        if (pickerOverlay) {
            pickerOverlay.style.left = rect.left + 'px';
            pickerOverlay.style.top = rect.top + 'px';
            pickerOverlay.style.width = Math.max(4, rect.width) + 'px';
            pickerOverlay.style.height = Math.max(4, rect.height) + 'px';
            pickerOverlay.style.display = 'block';
        }
        if (pickerBanner) {
            const label = pickerBanner.querySelector('[data-role="sel"]');
            if (label) label.textContent = buildStableSelector(el) || el.tagName.toLowerCase();
        }
    }

    function pickerClick(e) {
        if (!pickerActive) return;
        if (pickerBanner && pickerBanner.contains(e.target)) return;
        e.preventDefault();
        e.stopPropagation();
        e.stopImmediatePropagation();
        const target = pickerTarget;
        const selector = buildStableSelector(target);
        if (target && selector) {
            target.style.setProperty('display', 'none', 'important');
            const host = (location.hostname || '').replace(/^www\./i, '');
            globalThis.__stealthPickedRule = host ? `${host}##${selector}` : `##${selector}`;
            globalThis.__stealthPickerState = 'picked';
        } else {
            globalThis.__stealthPickerState = 'cancelled';
        }
        stopPicker(false);
    }

    function pickerKeyDown(e) {
        if (!pickerActive) return;
        if (e.key === 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            globalThis.__stealthPickerState = 'cancelled';
            stopPicker(false);
        }
    }

    function startPicker() {
        stopPicker(false);
        if (!document.body) return false;
        pickerActive = true;
        globalThis.__stealthPickedRule = '';
        globalThis.__stealthPickerState = 'active';

        pickerOverlay = document.createElement('div');
        pickerOverlay.id = PICKER_OVERLAY_ID;
        Object.assign(pickerOverlay.style, {
            position: 'fixed', zIndex: '2147483646', pointerEvents: 'none', display: 'none',
            border: '2px solid #087F69', background: 'rgba(120, 220, 197, 0.22)',
            borderRadius: '4px', boxSizing: 'border-box', transition: 'all 60ms ease-out'
        });

        pickerBanner = document.createElement('div');
        pickerBanner.id = PICKER_BANNER_ID;
        Object.assign(pickerBanner.style, {
            position: 'fixed', top: '14px', left: '50%', transform: 'translateX(-50%)',
            zIndex: '2147483647', background: '#17211F', color: '#EEF5F3',
            border: '1px solid #34443E', borderRadius: '10px', padding: '8px 14px',
            font: '13px/1.4 "Microsoft YaHei UI", "Segoe UI", sans-serif',
            boxShadow: '0 8px 24px rgba(0,0,0,0.42)', display: 'flex', alignItems: 'center', gap: '10px'
        });
        const info = document.createElement('span');
        info.textContent = '点击要屏蔽的页面元素（按 Esc 退出）：';
        const selSpan = document.createElement('code');
        selSpan.setAttribute('data-role', 'sel');
        Object.assign(selSpan.style, { color: '#78DCC5', maxWidth: '240px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' });
        selSpan.textContent = '移动鼠标选择…';
        const cancelBtn = document.createElement('button');
        cancelBtn.textContent = '取消';
        Object.assign(cancelBtn.style, {
            background: '#233F36', color: '#78DCC5', border: 'none', borderRadius: '6px',
            padding: '4px 10px', cursor: 'pointer', fontSize: '12px'
        });
        cancelBtn.addEventListener('click', ev => {
            ev.stopPropagation();
            globalThis.__stealthPickerState = 'cancelled';
            stopPicker(false);
        });
        pickerBanner.append(info, selSpan, cancelBtn);

        document.documentElement.append(pickerOverlay, pickerBanner);
        document.addEventListener('mousemove', pickerMove, true);
        document.addEventListener('click', pickerClick, true);
        document.addEventListener('keydown', pickerKeyDown, true);
        return true;
    }

    function stopPicker(resetState = true) {
        pickerActive = false;
        pickerTarget = null;
        document.removeEventListener('mousemove', pickerMove, true);
        document.removeEventListener('click', pickerClick, true);
        document.removeEventListener('keydown', pickerKeyDown, true);
        if (pickerOverlay) { pickerOverlay.remove(); pickerOverlay = null; }
        if (pickerBanner) { pickerBanner.remove(); pickerBanner = null; }
        if (resetState) globalThis.__stealthPickerState = 'idle';
    }

    // --- Public Host Controller API ---
    globalThis.__stealthAdBlock = {
        configure: function (cfg) {
            activeConfig = Object.assign({ enabled: false, annoyances: false, aggressive: false, css: '' }, cfg || {});
            if (activeConfig.enabled) {
                installSurrogates();
                installBeaconGuard();
                applyCosmeticCss(activeConfig.css || '');
                if (document.readyState === 'loading') {
                    document.addEventListener('DOMContentLoaded', () => { sweepDynamicAds(); startObserver(); }, { once: true });
                } else {
                    sweepDynamicAds();
                    startObserver();
                }
            } else {
                stopObserver();
                applyCosmeticCss('');
            }
            return hiddenCount;
        },
        getHiddenCount: function () {
            if (!activeConfig.enabled) return 0;
            return hiddenCount;
        },
        startPicker,
        stopPicker,
        pollPicker: function () {
            return {
                state: globalThis.__stealthPickerState || 'idle',
                rule: globalThis.__stealthPickedRule || ''
            };
        }
    };
})();
