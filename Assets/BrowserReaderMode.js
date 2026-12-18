// Stealth Immersive Reader Mode — CJK + English Readability Extractor & Shadow-DOM Typography Studio
(function () {
    'use strict';
    if (globalThis.__stealthReaderBooted) return;
    globalThis.__stealthReaderBooted = true;

    const HOST_ID = 'stealth-reader-overlay-9a3f1e';
    const UNLIKELY_RE = /combx|comment|community|disqus|extra|foot|header|menu|remark|rss|shoutbox|sidebar|sponsor|ad-break|agegate|pagination|pager|popup|tweet|twitter|share|social|related|recommend|breadcrumb|toolbar|copyright|login|signup|newsletter|cookie|modal|banner|promo|tuiguang|advert/i;
    const POSITIVE_RE = /article|body|content|entry|hentry|h-entry|main|page|post|text|blog|story|markdown-body|rich_media_content|post-richtext|article-content|detail-content|chapter/i;
    const STRIP_TAGS = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'IFRAME', 'OBJECT', 'EMBED', 'FORM', 'INPUT', 'SELECT', 'TEXTAREA', 'BUTTON', 'NAV', 'FOOTER', 'ASIDE', 'SVG', 'CANVAS', 'TEMPLATE', 'DIALOG']);
    const ALLOWED_TAGS = new Set(['H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'P', 'BLOCKQUOTE', 'PRE', 'CODE', 'UL', 'OL', 'LI', 'FIGURE', 'FIGCAPTION', 'IMG', 'TABLE', 'THEAD', 'TBODY', 'TR', 'TH', 'TD', 'HR', 'BR', 'STRONG', 'B', 'EM', 'I', 'U', 'S', 'DEL', 'MARK', 'SUB', 'SUP', 'A', 'SPAN', 'DIV', 'SECTION', 'ARTICLE', 'TIME', 'KBD', 'ABBR']);

    let savedScrollY = 0;
    let savedBodyOverflow = '';
    let activeOptions = { theme: 'Dark', fontFamily: 'Sans', fontSize: 18, lineHeight: 1.8, maxWidth: 760 };
    let settingsDirty = false;
    let escHandler = null;
    let readerShadow = null;

    function countWeightedText(text) {
        if (!text) return 0;
        const clean = text.replace(/\s+/g, ' ').trim();
        if (!clean) return 0;
        // Count CJK ideographs with weight 2.2 so Chinese/Japanese articles score accurately vs English words
        const cjk = (clean.match(/[\u3400-\u9FFF\uF900-\uFAFF]/g) || []).length;
        const nonCjk = clean.length - cjk;
        return cjk * 2.2 + nonCjk;
    }

    function countPunctuation(text) {
        return (text.match(/[,，。！？.!?;；、]/g) || []).length;
    }

    function getLinkDensity(el) {
        const total = Math.max(1, (el.textContent || '').trim().length);
        let linkLen = 0;
        el.querySelectorAll('a').forEach(a => { linkLen += (a.textContent || '').trim().length; });
        return linkLen / total;
    }

    function scoreElement(el) {
        const tag = el.tagName;
        if (STRIP_TAGS.has(tag)) return -1000;
        const idClass = (el.id || '') + ' ' + (typeof el.className === 'string' ? el.className : '');
        if (UNLIKELY_RE.test(idClass) && !POSITIVE_RE.test(idClass) && tag !== 'ARTICLE' && tag !== 'MAIN') return -500;

        let score = 0;
        if (tag === 'ARTICLE') score += 45;
        else if (tag === 'MAIN' || el.getAttribute('role') === 'main') score += 35;
        else if (tag === 'SECTION') score += 10;

        if (POSITIVE_RE.test(idClass)) score += 32;
        if (UNLIKELY_RE.test(idClass)) score -= 35;

        const paragraphs = el.querySelectorAll('p, blockquote, pre, li');
        let pText = 0;
        let punct = 0;
        let goodP = 0;
        for (const p of paragraphs) {
            const t = (p.textContent || '').trim();
            const w = countWeightedText(t);
            if (w >= 28) {
                goodP++;
                pText += w;
                punct += countPunctuation(t);
            }
        }
        // Fallback for articles using <div>/<br> instead of <p>
        if (goodP === 0) {
            const direct = (el.textContent || '').trim();
            pText = countWeightedText(direct) * 0.65;
            punct = countPunctuation(direct);
        }

        score += Math.min(260, pText / 14);
        score += Math.min(90, punct * 2.5);
        score += Math.min(40, goodP * 4);

        const linkDensity = getLinkDensity(el);
        score *= (1 - Math.min(0.88, linkDensity * 1.15));
        return score;
    }

    function findBestArticleNode() {
        if (!document.body) return null;
        const candidates = [];
        const nodes = document.body.querySelectorAll('article, main, [role="main"], section, div');
        let scanned = 0;
        for (const el of nodes) {
            if (++scanned > 900) break;
            if (el.id === HOST_ID || el.id === 'stealth-image-viewer-7b54c4') continue;
            const cs = getComputedStyle(el);
            if (cs.display === 'none' || cs.visibility === 'hidden') continue;
            const rawLen = (el.textContent || '').trim().length;
            if (rawLen < 120) continue;
            const s = scoreElement(el);
            if (s > 20) candidates.push({ el, score: s, len: rawLen });
        }
        if (candidates.length === 0) return null;
        candidates.sort((a, b) => b.score - a.score);
        // Prefer tightest high-scoring container (avoid selecting whole <body> wrapper if a child scores nearly as high)
        let best = candidates[0];
        for (let i = 1; i < Math.min(candidates.length, 6); i++) {
            const c = candidates[i];
            if (best.el.contains(c.el) && c.score >= best.score * 0.82) {
                best = c;
            }
        }
        return best;
    }

    function extractMetadata() {
        const meta = (sel) => document.querySelector(sel)?.getAttribute('content')?.trim() || '';
        let title = meta('meta[property="og:title"]') || meta('meta[name="twitter:title"]');
        const h1 = document.querySelector('article h1, main h1, h1')?.textContent?.trim();
        if (!title || (h1 && h1.length >= 6 && h1.length <= 140)) {
            title = h1 || title || document.title || location.hostname;
        }
        // Clean trailing " - Site Name" when derived from document.title
        if (title === document.title && title.length > 20) {
            const stripped = title.replace(/\s+[-|–—·_]\s+[^-|–—·_]{2,32}$/, '').trim();
            if (stripped.length >= 8) title = stripped;
        }

        const author = meta('meta[name="author"]')
            || meta('meta[property="article:author"]')
            || document.querySelector('[rel="author"], .author, .byline, .post-author')?.textContent?.trim()?.slice(0, 60)
            || '';
        const siteName = meta('meta[property="og:site_name"]') || location.hostname.replace(/^www\./i, '');
        const rawDate = meta('meta[property="article:published_time"]')
            || meta('meta[name="pubdate"]')
            || document.querySelector('time[datetime]')?.getAttribute('datetime')
            || document.querySelector('time')?.textContent?.trim()
            || '';
        let published = '';
        if (rawDate) {
            const parsed = Date.parse(rawDate);
            if (!Number.isNaN(parsed)) {
                const d = new Date(parsed);
                published = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
            } else {
                published = rawDate.slice(0, 32);
            }
        }
        return { title, author, siteName, published };
    }

    function resolveImageSrc(img) {
        const candidates = [
            img.getAttribute('data-src'),
            img.getAttribute('data-original'),
            img.getAttribute('data-actualsrc'),
            img.getAttribute('data-lazy-src'),
            img.currentSrc,
            img.getAttribute('src')
        ];
        for (const c of candidates) {
            if (!c || c.startsWith('data:image/svg+xml') || c.includes('placeholder') && c.length < 40) continue;
            try {
                const u = new URL(c, document.baseURI);
                if (/^(https?:|blob:|data:image\/)/i.test(u.href)) return u.href;
            } catch { }
        }
        return '';
    }

    function sanitizeClone(sourceNode, articleTitle) {
        const clone = document.createElement('div');
        const sourceCopy = sourceNode.cloneNode(true);
        while (sourceCopy.firstChild) clone.appendChild(sourceCopy.firstChild);

        // Remove unwanted nodes & ad containers
        clone.querySelectorAll('script, style, noscript, iframe, object, embed, form, input, select, textarea, button, nav, footer, aside, svg, canvas, template, dialog, [aria-hidden="true"], [data-stealth-ab-hidden]').forEach(n => n.remove());
        clone.querySelectorAll('*').forEach(el => {
            const idClass = (el.id || '') + ' ' + (typeof el.className === 'string' ? el.className : '');
            if (UNLIKELY_RE.test(idClass) && !POSITIVE_RE.test(idClass)) {
                if ((el.textContent || '').trim().length < 280) el.remove();
            }
        });

        // Remove duplicate H1 matching extracted title
        const firstH1 = clone.querySelector('h1');
        if (firstH1) {
            const h1Text = (firstH1.textContent || '').trim();
            if (h1Text === articleTitle.trim() || articleTitle.trim().startsWith(h1Text)) {
                firstH1.remove();
            }
        }

        // Clean attributes, promote lazy images, drop tracking pixels
        const all = Array.from(clone.querySelectorAll('*'));
        for (const el of all) {
            if (!ALLOWED_TAGS.has(el.tagName)) {
                el.remove();
                continue;
            }
            if (el.tagName === 'IMG') {
                const src = resolveImageSrc(el);
                const w = Number(el.getAttribute('width')) || 0;
                const h = Number(el.getAttribute('height')) || 0;
                if (!src || (w > 0 && w <= 4 && h > 0 && h <= 4)) {
                    el.remove();
                    continue;
                }
                const alt = el.getAttribute('alt') || '';
                for (const attr of Array.from(el.attributes)) el.removeAttribute(attr.name);
                el.setAttribute('src', src);
                if (alt) el.setAttribute('alt', alt);
                el.setAttribute('loading', 'lazy');
                el.setAttribute('decoding', 'async');
                continue;
            }
            if (el.tagName === 'A') {
                const href = el.getAttribute('href');
                let safeHref = '';
                if (href) {
                    try {
                        const u = new URL(href, document.baseURI);
                        if (u.protocol === 'http:' || u.protocol === 'https:') safeHref = u.href;
                    } catch { }
                }
                for (const attr of Array.from(el.attributes)) el.removeAttribute(attr.name);
                if (safeHref) {
                    el.setAttribute('href', safeHref);
                    el.setAttribute('rel', 'noopener noreferrer');
                }
                continue;
            }
            const colspan = el.getAttribute('colspan');
            const rowspan = el.getAttribute('rowspan');
            for (const attr of Array.from(el.attributes)) el.removeAttribute(attr.name);
            if (colspan) el.setAttribute('colspan', colspan);
            if (rowspan) el.setAttribute('rowspan', rowspan);
        }

        // Remove empty paragraphs/divs with no text or media
        clone.querySelectorAll('p, div, section').forEach(el => {
            if (!(el.textContent || '').trim() && !el.querySelector('img, hr, pre, table')) {
                el.remove();
            }
        });

        return clone;
    }

    function computeWordStats(text) {
        const clean = (text || '').trim();
        const cjk = (clean.match(/[\u3400-\u9FFF\uF900-\uFAFF]/g) || []).length;
        const latinWords = (clean.replace(/[\u3400-\u9FFF\uF900-\uFAFF]/g, ' ').match(/[A-Za-z0-9'-]+/g) || []).length;
        const totalUnits = cjk + latinWords;
        const minutes = Math.max(1, Math.round(cjk / 380 + latinWords / 220));
        return { totalUnits, minutes };
    }

    function probe() {
        try {
            const best = findBestArticleNode();
            if (!best) return { readable: false, score: 0, active: !!readerShadow?.host.isConnected };
            const stats = computeWordStats(best.el.textContent || '');
            const readable = best.score >= 48 && stats.totalUnits >= 80;
            return {
                readable,
                score: Math.round(best.score),
                wordCount: stats.totalUnits,
                readingMinutes: stats.minutes,
                active: !!readerShadow?.host.isConnected
            };
        } catch {
            return { readable: false, score: 0, active: false };
        }
    }

    const THEMES = {
        Dark:  { bg: '#0C1715', surface: '#152622', border: '#263D37', text: '#F0F5F4', muted: '#A7BAB6', accent: '#91E5CD', accentBg: '#06261F', codeBg: '#152622' },
        Light: { bg: '#F8FBFA', surface: '#FFFFFF', border: '#E3EBE9', text: '#152622', muted: '#48635D', accent: '#07634F', accentBg: '#E1F8F1', codeBg: '#F0F5F4' },
        Sepia: { bg: '#F6EFE2', surface: '#FBF7EE', border: '#E3D7C3', text: '#362D23', muted: '#7A6B59', accent: '#8C5A2B', accentBg: '#ECE0CC', codeBg: '#EFE6D5' },
        Dim:   { bg: '#1C2026', surface: '#242A32', border: '#353D48', text: '#D6DCE5', muted: '#8E99A8', accent: '#78DCC5', accentBg: '#243A3A', codeBg: '#21272F' }
    };

    const FONTS = {
        Sans:  '"Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", sans-serif',
        Serif: '"Noto Serif SC", "Songti SC", "SimSun", Georgia, "Times New Roman", serif',
        Mono:  '"Cascadia Mono", Consolas, Menlo, "Microsoft YaHei UI", monospace'
    };

    function applyReaderThemeVars(shadowRoot) {
        const wrap = shadowRoot.getElementById('sr-root');
        if (!wrap) return;
        const t = THEMES[activeOptions.theme] || THEMES.Dark;
        const f = FONTS[activeOptions.fontFamily] || FONTS.Sans;
        wrap.style.setProperty('--bg', t.bg);
        wrap.style.setProperty('--surface', t.surface);
        wrap.style.setProperty('--border', t.border);
        wrap.style.setProperty('--text', t.text);
        wrap.style.setProperty('--muted', t.muted);
        wrap.style.setProperty('--accent', t.accent);
        wrap.style.setProperty('--accent-bg', t.accentBg);
        wrap.style.setProperty('--code-bg', t.codeBg);
        wrap.style.setProperty('--font', f);
        wrap.style.setProperty('--heading', f === FONTS.Sans ? '"Segoe UI Variable Display", "Segoe UI", "Noto Sans SC", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", sans-serif' : f);
        wrap.style.setProperty('--size', `${activeOptions.fontSize}px`);
        wrap.style.setProperty('--lh', String(activeOptions.lineHeight));
        wrap.style.setProperty('--maxw', `${activeOptions.maxWidth}px`);

        shadowRoot.querySelectorAll('[data-theme]').forEach(btn => {
            btn.classList.toggle('active', btn.getAttribute('data-theme') === activeOptions.theme);
        });
        shadowRoot.querySelectorAll('[data-font]').forEach(btn => {
            btn.classList.toggle('active', btn.getAttribute('data-font') === activeOptions.fontFamily);
        });
        shadowRoot.querySelectorAll('[data-lh]').forEach(btn => {
            btn.classList.toggle('active', Math.abs(Number(btn.getAttribute('data-lh')) - activeOptions.lineHeight) < 0.08);
        });
        shadowRoot.querySelectorAll('[data-width]').forEach(btn => {
            btn.classList.toggle('active', Number(btn.getAttribute('data-width')) === activeOptions.maxWidth);
        });
        const sizeLabel = shadowRoot.getElementById('sr-size-val');
        if (sizeLabel) sizeLabel.textContent = String(activeOptions.fontSize);
    }

    function enter(options) {
        if (readerShadow?.host.isConnected) {
            return { ok: true, alreadyActive: true };
        }
        if (!document.body) return { ok: false, reason: '页面尚未加载完成。' };

        if (options) {
            activeOptions = Object.assign({}, activeOptions, options);
            if (activeOptions.theme === 'Auto') activeOptions.theme = options.appDark ? 'Dark' : 'Light';
        }
        if (!THEMES[activeOptions.theme]) activeOptions.theme = 'Dark';

        const meta = extractMetadata();
        let best = findBestArticleNode();
        let contentNode;
        if (best) {
            contentNode = sanitizeClone(best.el, meta.title);
        } else {
            // Graceful fallback: gather meaningful paragraphs from document.body
            const fallback = document.createElement('div');
            const paras = document.body.querySelectorAll('h1, h2, h3, p, blockquote, pre');
            for (const p of paras) {
                if ((p.textContent || '').trim().length >= 16) {
                    fallback.appendChild(p.cloneNode(true));
                }
            }
            contentNode = sanitizeClone(fallback, meta.title);
        }

        const plainText = (contentNode.textContent || '').trim();
        if (plainText.length < 30 && !contentNode.querySelector('img')) {
            return { ok: false, reason: '当前网页缺少可提取的正文内容。' };
        }

        const stats = computeWordStats(plainText);
        savedScrollY = window.scrollY;
        savedBodyOverflow = document.body.style.overflow;
        document.documentElement.setAttribute('data-stealth-reader', 'on');
        document.body.style.overflow = 'hidden';

        const host = document.createElement('div');
        host.id = HOST_ID;
        Object.assign(host.style, {
            position: 'fixed', inset: '0', zIndex: '2147483645',
            width: '100vw', height: '100vh', margin: '0', padding: '0'
        });
        const shadow = host.attachShadow({ mode: 'closed' });
        readerShadow = shadow;

        // Collect headings for TOC
        const headings = [];
        let headingSeq = 0;
        contentNode.querySelectorAll('h2, h3').forEach(h => {
            const label = (h.textContent || '').trim();
            if (label.length >= 2 && label.length <= 120) {
                const hid = `sr-h-${++headingSeq}`;
                h.setAttribute('id', hid);
                headings.push({ id: hid, level: h.tagName === 'H3' ? 3 : 2, text: label });
            }
        });

        const style = document.createElement('style');
        style.textContent = `
:host { all: initial; }
#sr-root {
  position: fixed; inset: 0; background: var(--bg); color: var(--text);
  font-family: "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", sans-serif; display: flex; flex-direction: column;
  animation: sr-fade 220ms cubic-bezier(0.1, 0.9, 0.2, 1.0);
}
@keyframes sr-fade { from { opacity: 0; transform: translateY(8px); } to { opacity: 1; transform: translateY(0); } }
#sr-progress-track { position: fixed; top: 0; left: 0; right: 0; height: 2.5px; background: transparent; z-index: 20; pointer-events: none; }
#sr-progress-bar { height: 100%; width: 0%; background: var(--accent); transition: width 80ms linear; }
#sr-topbar {
  position: sticky; top: 0; z-index: 15; background: var(--surface);
  border-bottom: 1px solid var(--border); padding: 8px 18px;
  display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap;
}
.sr-group { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.sr-btn {
  appearance: none; border: 1px solid transparent; background: transparent; color: var(--text);
  border-radius: 7px; padding: 5px 10px; font-size: 13px; cursor: pointer;
  font-family: "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", sans-serif; transition: background 120ms, border-color 120ms;
}
.sr-btn:hover { background: var(--accent-bg); }
.sr-btn.active { background: var(--accent-bg); color: var(--accent); border-color: var(--accent); font-weight: 600; }
.sr-btn.primary { background: var(--accent-bg); color: var(--accent); font-weight: 600; }
.sr-sep { width: 1px; height: 18px; background: var(--border); margin: 0 4px; }
.sr-pct { font-size: 13px; color: var(--muted); min-width: 38px; }
#sr-layout { flex: 1; overflow-y: auto; display: flex; justify-content: center; position: relative; scroll-behavior: smooth; }
#sr-toc {
  position: sticky; top: 24px; align-self: flex-start; width: 230px; max-height: calc(100vh - 96px);
  overflow-y: auto; margin: 32px 0 32px 24px; padding: 14px; border-radius: 10px;
  background: var(--surface); border: 1px solid var(--border); display: none; flex-shrink: 0;
}
#sr-toc.open { display: block; }
#sr-toc-title { font-size: 13px; font-weight: 600; color: var(--muted); margin-bottom: 8px; letter-spacing: normal; }
.sr-toc-link {
  display: block; padding: 5px 8px; border-radius: 6px; color: var(--text); text-decoration: none;
  font-size: 13px; line-height: 1.45; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.sr-toc-link.l3 { padding-left: 20px; color: var(--muted); font-size: 13px; }
.sr-toc-link:hover { background: var(--accent-bg); color: var(--accent); }
#sr-main {
  width: 100%; max-width: var(--maxw); padding: 40px 28px 96px; box-sizing: border-box;
  font-size: var(--size); line-height: var(--lh);
}
#sr-body { font-family:var(--font) }
#sr-title, #sr-body :is(h1,h2,h3,h4) { font-family:var(--heading) }
#sr-header { margin-bottom: 28px; padding-bottom: 20px; border-bottom: 1px solid var(--border); }
#sr-title { font-size: 1.85em; line-height: 1.32; font-weight: 600; margin: 0 0 12px; letter-spacing: normal; }
#sr-meta { font-size: 13px; color: var(--muted); display: flex; flex-wrap: wrap; gap: 8px 14px; align-items: center; }
#sr-meta a { color: var(--accent); text-decoration: none; }
#sr-meta a:hover { text-decoration: underline; }
#sr-body p { margin: 0 0 1.15em; text-align: start; word-break: break-word; }
#sr-body h1, #sr-body h2, #sr-body h3, #sr-body h4 { margin: 1.65em 0 0.65em; line-height: 1.38; font-weight: 600; }
#sr-body h2 { font-size: 1.35em; padding-bottom: 6px; border-bottom: 1px solid var(--border); }
#sr-body h3 { font-size: 1.15em; }
#sr-body a { color: var(--accent); text-decoration: underline; text-underline-offset: 3px; }
#sr-body blockquote {
  margin: 1.2em 0; padding: 10px 16px; border-left: 3.5px solid var(--accent);
  background: var(--surface); border-radius: 0 8px 8px 0; color: var(--muted);
}
#sr-body pre {
  background: var(--code-bg); border: 1px solid var(--border); border-radius: 8px;
  padding: 14px 16px; overflow-x: auto; font-size: 0.85em; line-height: 1.6;
  font-family: "Cascadia Mono", Consolas, Menlo, "Microsoft YaHei UI", monospace; margin: 1.2em 0;
}
#sr-body code {
  background: var(--code-bg); border-radius: 4px; padding: 2px 5px;
  font-size: 0.88em; font-family: "Cascadia Mono", Consolas, Menlo, "Microsoft YaHei UI", monospace;
}
#sr-body pre code { background: transparent; padding: 0; }
#sr-body img {
  display: block; max-width: 100%; height: auto; margin: 1.4em auto;
  border-radius: 8px; box-shadow: 0 4px 16px rgba(0,0,0,0.18);
  cursor: zoom-in; transition: transform 160ms ease, box-shadow 160ms ease;
}
#sr-body img:hover { transform: scale(1.008); box-shadow: 0 8px 24px rgba(0,0,0,0.26); }
#sr-top-btn {
  position: fixed; right: 26px; bottom: 26px; z-index: 25;
  width: 40px; height: 40px; border-radius: 20px; border: 1px solid var(--border);
  background: var(--surface); color: var(--accent); font-size: 16px; font-weight: 600;
  box-shadow: 0 6px 20px rgba(0,0,0,0.28); cursor: pointer;
  opacity: 0; pointer-events: none; transform: translateY(8px);
  transition: opacity 180ms ease, transform 180ms ease, background 120ms ease;
}
#sr-top-btn.show { opacity: 1; pointer-events: auto; transform: translateY(0); }
#sr-top-btn:hover { background: var(--accent-bg); }
#sr-lightbox {
  position: fixed; inset: 0; z-index: 40; display: none;
  background: rgba(8, 12, 11, 0.9); backdrop-filter: blur(8px);
  align-items: center; justify-content: center; flex-direction: column;
  padding: 28px; box-sizing: border-box; cursor: zoom-out;
}
#sr-lightbox.open { display: flex; animation: sr-fade 160ms ease-out; }
#sr-lightbox img {
  max-width: 92vw; max-height: 82vh; border-radius: 8px;
  box-shadow: 0 12px 42px rgba(0,0,0,0.6); object-fit: contain;
}
#sr-lightbox-cap {
  margin-top: 12px; color: #D7E5E1; font-size: 13px; max-width: 80vw;
  text-align: center; line-height: 1.5;
}
#sr-body figure { margin: 1.4em 0; text-align: center; }
#sr-body figcaption { font-size: 0.8em; color: var(--muted); margin-top: 6px; }
#sr-body ul, #sr-body ol { margin: 0 0 1.2em; padding-left: 1.6em; }
#sr-body li { margin-bottom: 0.4em; }
#sr-body hr { border: none; border-top: 1px solid var(--border); margin: 2em 0; }
#sr-body table { width: 100%; border-collapse: collapse; margin: 1.4em 0; font-size: 0.88em; }
#sr-body th, #sr-body td { border: 1px solid var(--border); padding: 8px 10px; text-align: left; }
#sr-body th { background: var(--surface); font-weight: 600; }
@media (forced-colors: active) {
  #sr-root { --bg:Canvas !important; --text:CanvasText !important; --muted:CanvasText !important;
    --surface:Canvas !important; --accent:LinkText !important; --accent-bg:Canvas !important;
    --border:ButtonText !important; --code-bg:Canvas !important; }
  .sr-btn.active { outline:2px solid Highlight; outline-offset:-2px }
}
@media (prefers-reduced-motion: reduce) {
  #sr-root, #sr-progress-bar, .sr-btn { transition:none; animation:none }
}
@media (max-width: 980px) { #sr-toc { display: none !important; } }
`;

        const rootEl = document.createElement('div');
        rootEl.id = 'sr-root';
        rootEl.innerHTML = `
<div id="sr-progress-track"><div id="sr-progress-bar"></div></div>
<div id="sr-topbar">
  <div class="sr-group">
    <button class="sr-btn primary" id="sr-exit-btn">← 退出阅读模式</button>
    <button class="sr-btn" id="sr-toc-btn" style="display:${headings.length >= 2 ? 'inline-block' : 'none'}">目录 (${headings.length})</button>
    <button class="sr-btn" id="sr-copy-btn" title="复制纯净正文文本">复制正文</button>
    <span class="sr-pct" id="sr-pct">0% · 约剩 ${stats.minutes} 分钟</span>
  </div>
  <div class="sr-group">
    <button class="sr-btn" data-theme="Dark">暗夜</button>
    <button class="sr-btn" data-theme="Dim">柔墨</button>
    <button class="sr-btn" data-theme="Sepia">护眼</button>
    <button class="sr-btn" data-theme="Light">纸白</button>
    <span class="sr-sep"></span>
    <button class="sr-btn" data-font="Sans">无衬线</button>
    <button class="sr-btn" data-font="Serif">衬线</button>
    <button class="sr-btn" data-font="Mono">等宽</button>
    <span class="sr-sep"></span>
    <button class="sr-btn" id="sr-size-dec">A−</button>
    <span id="sr-size-val" style="font-size: 13px;color:var(--muted);min-width:22px;text-align:center;">18</span>
    <button class="sr-btn" id="sr-size-inc">A+</button>
    <span class="sr-sep"></span>
    <button class="sr-btn" data-lh="1.55">紧</button>
    <button class="sr-btn" data-lh="1.8">适</button>
    <button class="sr-btn" data-lh="2.05">宽</button>
    <span class="sr-sep"></span>
    <button class="sr-btn" data-width="640">窄栏</button>
    <button class="sr-btn" data-width="760">标准</button>
    <button class="sr-btn" data-width="920">宽屏</button>
  </div>
</div>
<div id="sr-layout">
  <aside id="sr-toc"><div id="sr-toc-title">文章目录</div><div id="sr-toc-list"></div></aside>
  <article id="sr-main">
    <header id="sr-header">
      <h1 id="sr-title"></h1>
      <div id="sr-meta"></div>
    </header>
    <div id="sr-body"></div>
  </article>
</div>
<button id="sr-top-btn" title="返回顶部" aria-label="返回顶部">↑</button>
<div id="sr-lightbox" role="dialog" aria-label="图片放大预览"><img id="sr-lightbox-img" alt=""><div id="sr-lightbox-cap"></div></div>`;

        shadow.append(style, rootEl);

        shadow.getElementById('sr-title').textContent = meta.title;
        const metaEl = shadow.getElementById('sr-meta');
        const metaItems = [];
        if (meta.siteName) metaItems.push(meta.siteName);
        if (meta.author) metaItems.push(meta.author);
        if (meta.published) metaItems.push(meta.published);
        metaItems.push(`约 ${stats.minutes} 分钟 · ${stats.totalUnits.toLocaleString()} 字`);
        metaEl.textContent = metaItems.join(' · ');

        shadow.getElementById('sr-body').appendChild(contentNode);

        if (headings.length >= 2) {
            const tocList = shadow.getElementById('sr-toc-list');
            for (const h of headings) {
                const a = document.createElement('a');
                a.href = '#' + h.id;
                a.className = 'sr-toc-link' + (h.level === 3 ? ' l3' : '');
                a.textContent = h.text;
                a.addEventListener('click', ev => {
                    ev.preventDefault();
                    const target = shadow.getElementById(h.id);
                    if (target) target.scrollIntoView({ behavior: 'smooth', block: 'start' });
                });
                tocList.appendChild(a);
            }
            const tocBtn = shadow.getElementById('sr-toc-btn');
            const tocAside = shadow.getElementById('sr-toc');
            tocBtn.addEventListener('click', () => {
                const open = tocAside.classList.toggle('open');
                tocBtn.classList.toggle('active', open);
            });
        }

        // Scroll progress bar + live remaining reading time + back-to-top pill
        const layout = shadow.getElementById('sr-layout');
        const progressBar = shadow.getElementById('sr-progress-bar');
        const pctEl = shadow.getElementById('sr-pct');
        const topBtn = shadow.getElementById('sr-top-btn');
        layout.addEventListener('scroll', () => {
            const max = Math.max(1, layout.scrollHeight - layout.clientHeight);
            const ratio = Math.min(1, Math.max(0, layout.scrollTop / max));
            const pct = Math.round(ratio * 100);
            progressBar.style.width = pct + '%';
            const remMin = pct >= 98 ? 0 : Math.max(1, Math.ceil(stats.minutes * (1 - ratio)));
            pctEl.textContent = remMin === 0 ? `${pct}% · 已读完` : `${pct}% · 约剩 ${remMin} 分钟`;
            topBtn.classList.toggle('show', layout.scrollTop > 320);
        }, { passive: true });
        topBtn.addEventListener('click', () => layout.scrollTo({ top: 0, behavior: 'smooth' }));

        // Click-to-zoom Image Lightbox inside Shadow DOM
        const lightbox = shadow.getElementById('sr-lightbox');
        const lightboxImg = shadow.getElementById('sr-lightbox-img');
        const lightboxCap = shadow.getElementById('sr-lightbox-cap');
        const closeLightbox = () => lightbox.classList.remove('open');
        lightbox.addEventListener('click', closeLightbox);
        shadow.querySelectorAll('#sr-body img').forEach(img => {
            img.addEventListener('click', ev => {
                ev.stopPropagation();
                lightboxImg.src = img.currentSrc || img.src;
                lightboxCap.textContent = img.alt || '';
                lightbox.classList.add('open');
            });
        });

        // One-click clean text copy
        const copyBtn = shadow.getElementById('sr-copy-btn');
        copyBtn.addEventListener('click', event => {
            if (!event.isTrusted) return;
            const bodyText = shadow.getElementById('sr-body').innerText || plainText;
            const full = `${meta.title}\n\n${bodyText.trim()}`;
            const done = () => {
                copyBtn.textContent = '✓ 已复制';
                copyBtn.classList.add('active');
                setTimeout(() => { copyBtn.textContent = '复制正文'; copyBtn.classList.remove('active'); }, 1800);
            };
            if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
                navigator.clipboard.writeText(full).then(done).catch(() => { copyBtn.textContent = '复制失败'; });
            } else {
                copyBtn.textContent = '复制不可用';
            }
        });

        // Interactive typography controls
        shadow.getElementById('sr-exit-btn').addEventListener('click', () => exit());
        shadow.querySelectorAll('[data-theme]').forEach(b => b.addEventListener('click', () => {
            activeOptions.theme = b.getAttribute('data-theme');
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        }));
        shadow.querySelectorAll('[data-font]').forEach(b => b.addEventListener('click', () => {
            activeOptions.fontFamily = b.getAttribute('data-font');
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        }));
        shadow.getElementById('sr-size-dec').addEventListener('click', () => {
            activeOptions.fontSize = Math.max(14, activeOptions.fontSize - 2);
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        });
        shadow.getElementById('sr-size-inc').addEventListener('click', () => {
            activeOptions.fontSize = Math.min(28, activeOptions.fontSize + 2);
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        });
        shadow.querySelectorAll('[data-lh]').forEach(b => b.addEventListener('click', () => {
            activeOptions.lineHeight = Number(b.getAttribute('data-lh'));
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        }));
        shadow.querySelectorAll('[data-width]').forEach(b => b.addEventListener('click', () => {
            activeOptions.maxWidth = Number(b.getAttribute('data-width'));
            settingsDirty = true;
            applyReaderThemeVars(shadow);
        }));

        escHandler = (e) => {
            if (e.key === 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                if (lightbox.classList.contains('open')) {
                    closeLightbox();
                    return;
                }
                exit();
            } else if (e.key === 'F9') {
                e.preventDefault();
                e.stopPropagation();
                exit();
            }
        };
        document.addEventListener('keydown', escHandler, true);

        applyReaderThemeVars(shadow);
        document.documentElement.appendChild(host);
        return { ok: true, title: meta.title, wordCount: stats.totalUnits, readingMinutes: stats.minutes, headings: headings.length };
    }

    function exit() {
        const host = readerShadow?.host;
        readerShadow = null;
        if (escHandler) {
            document.removeEventListener('keydown', escHandler, true);
            escHandler = null;
        }
        if (host) host.remove();
        document.documentElement.removeAttribute('data-stealth-reader');
        if (document.body) document.body.style.overflow = savedBodyOverflow;
        window.scrollTo(0, savedScrollY);
        return { ok: true, settings: settingsDirty ? Object.assign({}, activeOptions) : null };
    }

    function updateOptions(options) {
        if (!options) return;
        activeOptions = Object.assign({}, activeOptions, options);
        if (readerShadow?.host.isConnected) applyReaderThemeVars(readerShadow);
    }

    globalThis.__stealthReader = {
        probe,
        enter,
        exit,
        updateOptions,
        isActive: () => !!readerShadow?.host.isConnected,
        get shadowRoot() { return readerShadow; },
        consumeSettings: () => {
            if (!settingsDirty) return null;
            settingsDirty = false;
            return Object.assign({}, activeOptions);
        }
    };
})();
