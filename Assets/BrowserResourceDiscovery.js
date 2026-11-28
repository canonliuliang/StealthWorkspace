(async function discoverResources(wantedSource, requestedLimit = 256, renderThumbnail = () => "", knownPreviewIds = [], matchVideo = false) {
    const walkLimit = 4096;
    const limit = Math.min(walkLimit, Math.max(1, requestedLimit));
    const items = [], seen = new Set(), represented = new Set(), excluded = new Set();
    const knownPreviews = new Set(knownPreviewIds);
    let truncated = false, previewBudget = 40, previewChars = 0, addressChars = 0;
    const inline = globalThis.__stealthInlineResources ??= { next: 0, nodes: new WeakMap(), refs: new Map() };
    const previews = globalThis.__stealthResourcePreviews ??= { next: 0, nodes: new WeakMap(), refs: new Map() };
    const players = globalThis.__stealthResourcePlayers ??= { next: 0, nodes: new WeakMap(), refs: new Map() };
    const playerFor = new Map();
    const imageExt = /\.(?:jpe?g|jfif|png|apng|gif|webp|avif|heic|heif|bmp|tiff?|ico|svg)$/i;
    const videoExt = /\.(?:mp4|m4v|webm|mov|mkv|avi|wmv)$/i;
    const audioExt = /\.(?:mp3|m4a|aac|ogg|oga|opus|wav|flac)$/i;
    const documentExt = /\.(?:pdf|epub|txt|csv|xlsx?|docx?|pptx?|odt|ods|odp|zip|7z)$/i;
    let sliceStart = performance.now();
    async function yieldToPage() {
        await new Promise(resolve => setTimeout(resolve, 0));
        sliceStart = performance.now();
    }
    function address(raw) {
        if (!raw || typeof raw !== "string") return "";
        if (/^data:image\//i.test(raw)) return raw.length <= 45 * 1024 * 1024 ? raw : "";
        if (raw.length > 8192) return "";
        try {
            const url = new URL(raw, document.baseURI);
            if (url.username || url.password || !["http:", "https:", "blob:"].includes(url.protocol) ||
                (url.protocol === "blob:" && url.origin !== location.origin)) return "";
            url.hash = "";
            return url.href;
        } catch { return ""; }
    }
    function pathName(url) {
        if (!url || url.startsWith("data:") || url.startsWith("blob:")) return "";
        try { return decodeURIComponent(new URL(url).pathname.split("/").pop()).slice(0, 180); }
        catch { return ""; }
    }
    function fileKind(name) {
        if (imageExt.test(name)) return "Image";
        if (audioExt.test(name)) return "Audio";
        if (videoExt.test(name)) return "Video";
        if (documentExt.test(name)) return "Document";
        return "";
    }
    function declaredKind(type) {
        const mime = (type || "").split(";")[0].trim().toLowerCase();
        if (/^image\/(jpeg|png|apng|gif|webp|avif|bmp|svg\+xml|heic|heif|tiff|x-icon|vnd.microsoft.icon)$/.test(mime)) return "Image";
        if (/^audio\/(mpeg|mp3|mp4|ogg|aac|wav|wave|flac|opus|x-wav|x-flac|x-m4a)$/.test(mime)) return "Audio";
        if (/^video\/(mp4|webm|quicktime|x-matroska|x-msvideo|x-ms-wmv)$/.test(mime)) return "Video";
        if (mime === "application/pdf" || mime === "application/epub+zip" || mime === "text/csv" ||
            mime.startsWith("application/vnd.openxmlformats-officedocument.") || mime.startsWith("application/vnd.oasis.opendocument.")) return "Document";
        return "";
    }
    // Data URLs can contain megabytes. Keep their values inside this isolated
    // world and return a short handle. Detached nodes and their data can expire.
    function transferable(url, node) {
        if (!url.startsWith("data:")) return url;
        if (!node) return "";
        let values = inline.nodes.get(node);
        if (!values) { values = new Map(); inline.nodes.set(node, values); }
        let entry = values.get(url);
        if (entry && inline.refs.has(entry.id)) return entry.id;
        if (values.size >= 4) values.delete(values.keys().next().value);
        const id = "inline-image:" + (++inline.next);
        entry = { id, url, node: new WeakRef(node) };
        values.set(url, entry);
        if (inline.refs.size >= 8192) {
            const oldest = inline.refs.keys().next().value, prior = inline.refs.get(oldest)?.deref();
            if (prior) inline.nodes.get(prior.node.deref())?.delete(prior.url);
            inline.refs.delete(oldest);
        }
        inline.refs.set(id, new WeakRef(entry));
        return id;
    }
    // Keep commas inside candidate URLs, including signed query strings. Only
    // the active <picture> source is considered so art-directed variants stay distinct.
    function srcset(raw) {
        if (!raw || raw.length > 16384) return [];
        const out = [];
        let at = 0;
        while (at < raw.length && out.length < 48) {
            while (at < raw.length && /[\s,]/.test(raw[at])) at++;
            let end = at;
            while (end < raw.length && !/\s/.test(raw[end])) end++;
            let token = raw.slice(at, end), descriptor = "";
            if (!token) break;
            if (token.endsWith(",")) token = token.replace(/,+$/, "");
            else {
                const comma = raw.indexOf(",", end);
                descriptor = raw.slice(end, comma < 0 ? raw.length : comma).trim();
                end = comma < 0 ? raw.length : comma + 1;
            }
            at = end;
            const match = /^(\d+(?:\.\d+)?)(w|x)$/.exec(descriptor || "1x");
            const url = address(token);
            if (url && match && +match[1] > 0) out.push({ url, size: +match[1], unit: match[2] });
        }
        return out;
    }
    function responsive(img, current) {
        let candidates = srcset(img.getAttribute("srcset") || img.getAttribute("data-srcset"));
        if (img.parentElement?.localName === "picture") {
            for (const source of img.parentElement.children) {
                if (source === img) break;
                if (source.localName !== "source" || (source.media && !matchMedia(source.media).matches)) continue;
                const variants = srcset(source.srcset || source.getAttribute("data-srcset"));
                if (variants.some(v => v.url === current)) { candidates = variants; break; }
            }
        }
        if (!candidates.length || !candidates.every(v => v.unit === candidates[0].unit)) return [];
        const displayed = candidates.find(v => v.url === current);
        return candidates.filter(v => !displayed || v.size > displayed.size).sort((a, b) => b.size - a.size)
            .slice(0, 2).map(v => v.url);
    }
    function previewId(img, source) {
        if (!img?.complete || !img.naturalWidth || wantedSource) return 0;
        const previous = previews.nodes.get(img);
        if (previous?.source === source && previews.refs.has(previous.id)) return previous.id;
        // Virtual galleries often reuse the same element for the next image.
        // An old selection must never resolve to its replacement.
        if (previous) previews.refs.delete(previous.id);
        const id = ++previews.next;
        if (previews.refs.size >= 8192) previews.refs.delete(previews.refs.keys().next().value);
        previews.nodes.set(img, { id, source });
        previews.refs.set(id, new WeakRef(img));
        return id;
    }
    function preview(id, source) {
        if (!id || !previewBudget || previewChars >= 320000) return "";
        previewBudget--;
        if (knownPreviews.has(id)) return "";
        const value = renderThumbnail(id, source);
        if (previewChars + value.length > 320000) return "";
        previewChars += value.length;
        return value;
    }
    function playerId(url) {
        const player = playerFor.get(url);
        if (!player) return 0;
        let id = players.nodes.get(player);
        if (id && players.refs.has(id)) return id;
        id = ++players.next;
        if (players.refs.size >= walkLimit) players.refs.delete(players.refs.keys().next().value);
        players.nodes.set(player, id);
        players.refs.set(id, new WeakRef(player));
        return id;
    }
    function add(kind, choices, loaded, node, name, width = 0, height = 0, imageSource = "", networkMedia = false) {
        choices = [...new Set(choices.filter(Boolean))];
        if (choices.length > 5) choices = [...choices.slice(0, 4), choices.at(-1)];
        if (!choices.length || choices.some(u => excluded.has(u)) ||
            (wantedSource && !choices.includes(wantedSource) && loaded !== wantedSource)) return;
        if (seen.has(choices[0])) return;
        if (items.length >= limit) { truncated = true; return; }
        seen.add(choices[0]);
        for (const url of choices) represented.add(url);
        if (loaded) represented.add(loaded);
        const addresses = choices.map(u => transferable(u, node)).filter(Boolean);
        if (!addresses.length) return;
        addressChars += addresses.reduce((sum, value) => sum + value.length, 0);
        if (addressChars > 4 * 1024 * 1024) { truncated = true; return; }
        const labels = { Image: "网页图片", Audio: "网页音频", Video: "网页视频", Document: "网页文件" };
        const loadedRef = loaded && choices.includes(loaded) ? transferable(loaded, node) : "";
        const id = loadedRef && kind === "Image" ? previewId(node, loadedRef) : 0;
        items.push({ kind, addresses, loaded: loadedRef, previewId: id, original: !!imageSource, declaredOriginal: imageSource === "file", networkMedia,
            playerId: kind === "Audio" || kind === "Video" ? playerId(choices[0]) : 0,
            name: (name || pathName(choices[0]) || labels[kind]).slice(0, 180), width, height,
            thumbnail: preview(id, loadedRef) });
    }
    if (wantedSource && !address(wantedSource)) return { items: [], truncated: false };
    wantedSource = address(wantedSource);
    // Collect opt-outs (including <source> alternatives) before considering
    // ordinary links or another media element that points at the same URL.
    const mediaChoices = [];
    function isSegment(url) {
        const parsed = new URL(url);
        return /\.(?:m3u8?|mpd|m4s|cmf[av]|ism[av]|ts|key)$/i.test(parsed.pathname) ||
            /(?:^|[/_.-])(?:segments?\/|chunks?\/|fragments?\/|(?:seg(?:ment)?|frag(?:ment)?|chunk|init-stream)[-_.]?\d+(?:[/_.-]|$))/i.test(parsed.pathname) ||
            /(?:^|[?&])(?:range|byterange|segment|chunk|fragment)=(?:bytes=)?\d+(?:[-,]\d*)?(?:&|$)/i.test(parsed.search);
    }
    let hasUnattributedPlayer = false;
    for (const tag of ["video", "audio"]) {
        const media = document.getElementsByTagName(tag);
        for (let i = 0; i < Math.min(media.length, walkLimit); i++) {
            if (i % 32 === 0 && performance.now() - sliceStart > 10) await yieldToPage();
            const m = media[i];
            let url = address(m.currentSrc || m.getAttribute("src"));
            // Network-only tracks cannot be attributed safely when a player
            // uses MediaSource or encrypted media, even if one has a file MIME.
            hasUnattributedPlayer ||= !!m.mediaKeys || !!m.srcObject || url.startsWith("blob:");
            if (m.mediaKeys || m.controlsList?.contains("nodownload")) {
                if (url) excluded.add(url);
                const direct = address(m.getAttribute("src"));
                if (direct) excluded.add(direct);
                let hasSource = !!(url || direct);
                for (let n = 0; n < Math.min(m.children.length, 32); n++) {
                    const child = m.children[n];
                    const alternative = child.localName === "source" ? address(child.getAttribute("src")) : "";
                    if (alternative) { excluded.add(alternative); hasSource = true; }
                }
                if (!hasSource) hasUnattributedPlayer = true;
                continue;
            }
            // With preload=none the browser may not have selected a currentSrc yet.
            if (!url) {
                for (let n = 0; n < Math.min(m.children.length, 32); n++) {
                    const child = m.children[n];
                    if (child.localName !== "source" || (child.type && !m.canPlayType(child.type)) ||
                        (child.media && !matchMedia(child.media).matches)) continue;
                    url = address(child.getAttribute("src"));
                    if (url) break;
                }
            }
            if (!url || url.startsWith("blob:") || isSegment(url)) continue;
            if (!wantedSource || (matchVideo && tag === "video" && url === wantedSource)) {
                playerFor.set(url, m);
                mediaChoices.push([tag === "video" ? "Video" : "Audio", url]);
            }
        }
    }
    // A native video selection resolves only this player's current file, after
    // checking every player's opt-out above (including shared source URLs).
    if (matchVideo && wantedSource) {
        for (const [kind, url] of mediaChoices) add(kind, [url], "", null, "");
        return { items, truncated: false };
    }
    const images = document.images;
    for (let i = 0; i < Math.min(images.length, walkLimit); i++) {
        if (i % 4 === 0 && performance.now() - sliceStart > 10) await yieldToPage();
        const img = images[i], current = address(img.currentSrc || img.getAttribute("src"));
        const anchor = img.closest("a[href]"), linked = address(anchor?.getAttribute("href"));
        const full = linked && (imageExt.test(pathName(linked)) || imageExt.test(anchor.download) || /^image\//i.test(anchor.type)) ? linked : "";
        const declared = [full, address(img.getAttribute("data-original") || img.getAttribute("data-full") ||
            img.getAttribute("data-full-src") || img.getAttribute("data-zoom-image"))].filter(url => url && url !== current);
        const variants = responsive(img, current).filter(url => url !== current);
        const lazy = address(img.getAttribute("data-src") || img.getAttribute("data-lazy-src"));
        const alternatives = [...declared, ...variants, lazy].filter(url => url && url !== current);
        // Common lazy galleries share one transparent placeholder across hundreds
        // of images. Never save it as the fallback for a broken original.
        const placeholder = alternatives.length > 0 && img.naturalWidth <= 2 && img.naturalHeight <= 2;
        const candidates = [...alternatives, ...(placeholder || !current ? [] : [current])];
        const loaded = img.complete && img.naturalWidth ? current : "";
        add("Image", candidates, loaded, img, (full && candidates[0] === full && anchor.download) || pathName(candidates[0]) || img.alt,
            placeholder ? 0 : img.naturalWidth, placeholder ? 0 : img.naturalHeight, declared.length ? "file" : variants.length ? "responsive" : "");
        if (wantedSource && items.length) break;
        if (items.length === limit && i + 1 < images.length) { truncated = true; break; }
    }
    if (images.length > walkLimit) truncated = true;
    if (wantedSource) return { items, truncated: false };
    for (const [kind, url] of mediaChoices) add(kind, [url], "", null, "");
    const links = document.links;
    for (let i = 0; i < Math.min(links.length, walkLimit); i++) {
        if (i % 32 === 0 && performance.now() - sliceStart > 10) await yieldToPage();
        const a = links[i], url = address(a.getAttribute("href"));
        if (!url || represented.has(url) || url.startsWith("data:") || url.startsWith("blob:")) continue;
        const name = a.getAttribute("download") || pathName(url), kind = fileKind(name) || declaredKind(a.type);
        if (kind) add(kind, [url], "", null, name);
        if (items.length === limit && i + 1 < links.length) { truncated = true; break; }
    }
    if (links.length > walkLimit) truncated = true;
    // Resource Timing belongs to this top-level document. It adds CSS backgrounds
    // and recently loaded images whose elements were recycled by a virtual gallery.
    const requests = performance.getEntriesByType("resource");
    const start = Math.max(0, requests.length - walkLimit);
    const streaming = hasUnattributedPlayer || requests.slice(start).some(entry =>
        /(?:mpegurl|dash\+xml|mp2t)/i.test(entry.contentType || "") ||
        /\.(?:m3u8?|mpd)(?:[?#]|$)/i.test(entry.name));
    for (let i = start; i < requests.length; i++) {
        if (i % 32 === 0 && performance.now() - sliceStart > 10) await yieldToPage();
        const entry = requests[i], url = address(entry.name);
        if (!url || represented.has(url) || excluded.has(url) || url.startsWith("data:") || entry.responseStatus >= 400) continue;
        const type = declaredKind(entry.contentType), file = fileKind(pathName(url));
        if (entry.initiatorType === "img" || (["link", "css"].includes(entry.initiatorType) && (file === "Image" || type === "Image")))
            add("Image", [url], url, null, "");
        else if (["xmlhttprequest", "fetch"].includes(entry.initiatorType)) {
            if (type === "Image" || type === "Document") add(type, [url], "", null, "");
            else if ((type === "Audio" || type === "Video") && entry.responseStatus === 200 && !streaming && !isSegment(url))
                add(type, [url], "", null, "", 0, 0, "", true);
        }
        if (items.length === limit && i + 1 < requests.length) { truncated = true; break; }
    }
    return { items, truncated: truncated || requests.length > walkLimit };
})
