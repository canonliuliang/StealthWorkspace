// A single user-authorized read in the document's isolated world. Only the
// native caller owns the CDP object handle. Nothing is exposed on the page.
(() => {
    const controller = new AbortController();
    let reader, nextRead, remainder, offset = 0, ended = false;
    const chunkSize = 192 * 1024;
    let mediaGuard, denied = false;

    // Only active media reads install this check. A row kept after virtual
    // scrolling can be saved, while a site's subsequently declared opt-out wins.
    function watchMedia(address, fromNetwork, playerId) {
        const targets = new Set([address.split("#")[0]]);
        const selected = globalThis.__stealthResourcePlayers?.refs.get(playerId);
        let checkedAt = -Infinity, timer;
        function check(force = false, encryptedElement = null) {
            if (denied) return false;
            if (!force && performance.now() - checkedAt < 350) return true;
            checkedAt = performance.now();
            const previousPlayer = selected?.deref();
            if (previousPlayer?.mediaKeys || previousPlayer?.controlsList?.contains("nodownload") ||
                (previousPlayer && previousPlayer === encryptedElement)) return revoke();
            for (const tag of ["audio", "video"]) {
                const elements = document.getElementsByTagName(tag);
                if (elements.length > 4096) return revoke();
                for (const element of elements) {
                    const current = element.currentSrc || element.src || "";
                    if (fromNetwork && (element.mediaKeys || element.srcObject || current.startsWith("blob:") || element === encryptedElement))
                        return revoke();
                    if (!element.mediaKeys && !element.controlsList?.contains("nodownload") && element !== encryptedElement) continue;
                    if (element === selected?.deref()) return revoke();
                    const sources = [current, element.src];
                    if (element.children.length > 128) return revoke();
                    for (const child of element.children) if (child.localName === "source") sources.push(child.src);
                    if (sources.some(url => url && targets.has(url.split("#")[0])) || (fromNetwork && !sources.some(Boolean))) return revoke();
                }
            }
            return true;
        }
        function revoke() {
            denied = true;
            controller.abort();
            if (reader) reader.cancel().catch(() => {});
            return false;
        }
        function encrypted(event) { check(true, event.target); }
        const changes = new MutationObserver(records => {
            if (records.some(r => r.target.matches?.("audio,video,source"))) check(true);
        });
        if (check(true)) {
            changes.observe(document, { subtree: true, attributes: true, attributeFilter: ["controlslist", "src"] });
            document.addEventListener("encrypted", encrypted, true);
            // setMediaKeys() can change protection without a DOM mutation;
            // cover this as well while the server is slow to deliver a block.
            timer = setInterval(() => check(true), 1000);
        }
        return { check, targets, stop() {
            clearInterval(timer); changes.disconnect(); document.removeEventListener("encrypted", encrypted, true);
        } };
    }

    async function checkedMediaRead(action) {
        if (mediaGuard && !mediaGuard.check()) return { error: "restricted" };
        try {
            const value = await action();
            return mediaGuard && !mediaGuard.check(value === "") ? { error: "restricted" } : value;
        } catch (error) {
            if (denied) return { error: "restricted" };
            throw error;
        }
    }

    function encode(bytes) {
        if (typeof bytes.toBase64 === "function") return bytes.toBase64();
        let binary = "";
        for (let i = 0; i < bytes.length; i += 8192)
            binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
        return btoa(binary);
    }
    async function take(capacity, minimum = 1) {
        if (ended) return "";
        const buffer = new Uint8Array(capacity);
        const deadline = performance.now() + 120;
        let count = 0;
        while (count < capacity) {
            if (!remainder || offset === remainder.length) {
                // Coalesce fast reads, but deliver a partial block promptly on
                // a slow connection. Keep one pending read for the next call.
                if (count >= minimum && performance.now() >= deadline) break;
                nextRead ??= reader.read();
                let timer, next;
                try {
                    next = count < minimum ? await nextRead : await Promise.race([nextRead,
                        new Promise(resolve => { timer = setTimeout(() => resolve(null), Math.max(1, deadline - performance.now())); })]);
                } finally { if (timer) clearTimeout(timer); }
                if (!next) break;
                nextRead = null;
                if (next.done) { ended = true; break; }
                remainder = next.value;
                offset = 0;
            }
            const n = Math.min(capacity - count, remainder.length - offset);
            buffer.set(remainder.subarray(offset, offset + n), count);
            count += n;
            offset += n;
        }
        return encode(buffer.subarray(0, count));
    }
    // Inline content is already present in the DOM. Decode it directly so
    // saving it never starts a fetch (even on a page with connect-src 'none').
    function inlineResponse(input) {
        const comma = input.indexOf(",");
        if (comma < 5 || comma > 512) throw new TypeError();
        const header = input.slice(5, comma), mime = header.split(";")[0].toLowerCase();
        const base64 = /;base64$/i.test(header);
        const fragment = input.indexOf("#", comma);
        let raw = input.slice(comma + 1, fragment < 0 ? input.length : fragment);
        const headers = { "Content-Type": mime };
        if (base64) {
            raw = raw.replace(/%([\da-f]{2})/gi, (_, hex) => String.fromCharCode(parseInt(hex, 16))).replace(/[\t\n\f\r ]/g, "");
            headers["Content-Length"] = String(Math.floor(raw.replace(/=+$/, "").length * 3 / 4));
        }
        let at = 0;
        const stream = new ReadableStream({
            pull(target) {
                if (at === raw.length) { target.close(); return; }
                let end = Math.min(raw.length, at + 16384);
                if (!base64 && end < raw.length) {
                    if (/%[\da-f]?$/i.test(raw.slice(end - 2, end))) end = raw.lastIndexOf("%", end - 1);
                    if (/[\uD800-\uDBFF]/.test(raw[end - 1])) end--;
                }
                const part = raw.slice(at, end);
                at = end;
                if (base64) {
                    const bytes = typeof Uint8Array.fromBase64 === "function" ? Uint8Array.fromBase64(part) :
                        Uint8Array.from(atob(part), ch => ch.charCodeAt(0));
                    target.enqueue(bytes);
                } else {
                    const bytes = new TextEncoder().encode(part);
                    let written = 0;
                    for (let i = 0; i < bytes.length; i++) {
                        let value = bytes[i];
                        if (value === 37 && i + 2 < bytes.length) {
                            const hex = String.fromCharCode(bytes[i + 1], bytes[i + 2]);
                            if (/^[\da-f]{2}$/i.test(hex)) { value = parseInt(hex, 16); i += 2; }
                        }
                        bytes[written++] = value;
                    }
                    target.enqueue(bytes.subarray(0, written));
                }
            }
        });
        return new Response(stream, { headers });
    }
    async function readFileDescription(response) {
        const final = new URL(response.url);
        if (final.origin !== location.origin || !/^\/wiki\/File(?::|%3a)/i.test(final.pathname)) return { error: "type" };
        const limit = 512 * 1024;
        const charset = /charset\s*=\s*["']?([\w-]+)/i.exec(response.headers.get("content-type") || "")?.[1] || "utf-8";
        let decoder;
        try { decoder = new TextDecoder(charset); } catch { decoder = new TextDecoder(); }
        reader = response.body.getReader();
        let count = 0, html = "";
        while (count < limit) {
            const part = await reader.read();
            if (part.done) break;
            const bytes = part.value.subarray(0, limit - count);
            count += bytes.length;
            html += decoder.decode(bytes, { stream: true });
        }
        reader.cancel().catch(() => {});
        reader = null;
        return { description: html + decoder.decode(), documentUrl: final.href };
    }
    // A MIME from an earlier XHR establishes the kind, not file completeness.
    // On selection check the bytes the page is allowed to read. In particular,
    // MP4 media fragments often use exactly the same response MIME as a movie.
    function startsWithMediaFile(prefix, mime) {
        const bytes = atob(prefix), generic = !mime || /^(?:application|binary)\/octet-stream$/.test(mime);
        if (bytes.slice(4, 8) === "ftyp") {
            const boxSize = (bytes.charCodeAt(0) * 0x1000000 + (bytes.charCodeAt(1) << 16) +
                (bytes.charCodeAt(2) << 8) + bytes.charCodeAt(3));
            return (generic || /^(?:audio\/(?:mp4|x-m4a)|video\/(?:mp4|quicktime|x-m4v))$/.test(mime)) &&
                boxSize >= 16 && !/(?:dash|cmf[sc]|msdh|msix)/.test(bytes.slice(8, Math.min(boxSize, bytes.length))) &&
                !/(?:pssh|encv|enca|sinf)/.test(bytes);
        }
        if (/^(?:RIFF|RF64|RIFX)/.test(bytes))
            return bytes.slice(8, 12) === "WAVE" && (generic || /^audio\/(?:wav|wave|x-wav)$/.test(mime)) ||
                bytes.slice(8, 12) === "AVI " && (generic || mime === "video/x-msvideo");
        if (bytes.startsWith("\x1a\x45\xdf\xa3")) return generic || /^(?:video\/(?:x-matroska|webm)|audio\/webm)$/.test(mime);
        if (bytes.startsWith("\x30\x26\xb2\x75\x8e\x66\xcf\x11")) return generic || mime === "video/x-ms-wmv";
        if (bytes.startsWith("OggS")) return generic || /^(?:application\/ogg|audio\/(?:ogg|opus))$/.test(mime);
        if (bytes.startsWith("fLaC")) return generic || /^audio\/(?:x-)?flac$/.test(mime);
        if (bytes.startsWith("ADIF")) return generic || mime === "audio/aac";
        return (generic || /^audio\/(?:mp3|mpeg|aac)$/.test(mime)) &&
            (bytes.startsWith("ID3") || bytes.charCodeAt(0) === 255 && (bytes.charCodeAt(1) & 0xe0) === 0xe0);
    }
    async function open(input, allowFileDescription = false, networkMedia = false, isMedia = false, playerId = 0) {
            if (input.startsWith("inline-image:")) {
                input = globalThis.__stealthInlineResources?.refs.get(input)?.deref()?.url;
                if (!input) return { error: "expired" };
            }
            const url = new URL(input);
            if (url.username || url.password || !(["http:", "https:"].includes(url.protocol) ||
                (url.protocol === "blob:" && url.origin === location.origin) ||
                (url.protocol === "data:" && /^data:image\//i.test(input)))) return { error: "type" };
            if (isMedia || networkMedia) {
                mediaGuard = watchMedia(url.href, networkMedia, playerId);
                if (denied) return { error: "restricted" };
            }
            const response = url.protocol === "data:" ? inlineResponse(input) :
                await fetch(url, { method: "GET", mode: "cors", credentials: "same-origin",
                    cache: "no-store", signal: controller.signal });
            if (mediaGuard && response.url) {
                mediaGuard.targets.add(response.url.split("#")[0]);
                if (!mediaGuard.check(true)) return { error: "restricted" };
            }
            if (!response.ok || response.status === 206 || response.headers.has("content-range") || !response.body)
                return { error: "http", status: response.status };
            const mime = (response.headers.get("content-type") || "").split(";")[0].trim().toLowerCase();
            if (allowFileDescription && mime === "text/html" && url.origin === location.origin &&
                /^\/wiki\/File(?::|%3a)/i.test(url.pathname)) return readFileDescription(response);
            if (["text/html", "application/xhtml+xml", "application/dash+xml", "application/vnd.apple.mpegurl",
                "application/x-mpegurl", "audio/x-mpegurl", "video/mp2t"].includes(mime)) return { error: "type" };
            // A compressed Content-Length describes the wire body. Cross-origin
            // responses can hide Content-Encoding, so their decoded length is unknown.
            const header = response.headers.get("content-length");
            const encoding = response.headers.get("content-encoding");
            const length = response.type !== "cors" && (!encoding || encoding === "identity") && /^\d+$/.test(header || "") ?
                Number(header) : null;
            reader = response.body.getReader();
            const prefix = await take(1024, 128);
            if (networkMedia && !startsWithMediaFile(prefix, mime)) return { error: "type" };
            return { mime, length: Number.isSafeInteger(length) ? length : null,
                finalAddress: response.url && response.url.length <= 8192 ? response.url.split("#")[0] : "",
                disposition: (response.headers.get("content-disposition") || "").slice(0, 768), prefix };
    }
    return {
        open(...args) { return checkedMediaRead(() => open(...args)); },
        read() { return checkedMediaRead(() => take(chunkSize)); },
        close() {
            mediaGuard?.stop();
            controller.abort();
            if (reader) { reader.cancel().catch(() => {}); reader = null; }
            remainder = null;
            ended = true;
        }
    };
})()
