// Run with Node 22+ and the installed Microsoft Edge (or set EDGE_PATH).
// All requests, identities and content belong to these disposable loopback sites.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { promises as fs } from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../", import.meta.url));
const [scanCode, transferCode, thumbnailCode] = await Promise.all(["BrowserResourceDiscovery.js", "BrowserResourceTransfer.js", "BrowserResourceThumbnail.js"]
    .map(name => fs.readFile(path.join(root, "Assets", name), "utf8")));
const watchCode = await fs.readFile(path.join(root, "Assets", "BrowserResourceWatch.js"), "utf8");
const requestLog = [], servers = [];
const png = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j248AAAAASUVORK5CYII=", "base64");
const svg = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="160" height="128"><rect width="160" height="128"/></svg>');
const pdf = Buffer.concat([Buffer.from("%PDF-1.5 synthetic\n"), Buffer.alloc(900123, 0x57)]);
const wav = Buffer.alloc(44 + 160);
wav.write("RIFF"); wav.writeUInt32LE(wav.length - 8, 4); wav.write("WAVEfmt ", 8); wav.writeUInt32LE(16, 16);
wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(8000, 24); wav.writeUInt32LE(16000, 28);
wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write("data", 36); wav.writeUInt32LE(wav.length - 44, 40);
let videoFile;
async function site(name, serve) {
    const server = http.createServer((req, res) => {
        requestLog.push([name, req.url, !!req.headers.cookie]);
        serve(req, res);
    });
    servers.push(server);
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    return "http://127.0.0.1:" + server.address().port;
}
const secondary = await site("secondary", (req, res) => {
    if (req.url.startsWith("/allowed")) res.setHeader("Access-Control-Allow-Origin", "*");
    if (req.url === "/opaque-audio") return res.writeHead(200, { "Content-Type": "audio/wav" }).end(wav);
    res.writeHead(200, { "Content-Type": "image/png" }).end(png);
});
const primary = await site("primary", (req, res) => {
    const uri = new URL(req.url, "http://fixture/").pathname;
    if (uri === "/" || uri === "/strict") {
        res.setHeader("Set-Cookie", "fixture_auth=localtest; HttpOnly; SameSite=Lax; Path=/");
        if (uri === "/strict") res.setHeader("Content-Security-Policy", "default-src 'self'; connect-src 'none'; img-src 'self' data:");
        res.writeHead(200, { "Content-Type": "text/html" });
        return res.end('<title>Collection fixture</title><link rel="icon" href="data:,"><a href="/auth.png"><img src="/thumb.svg"></a>' +
            '<a href="/auth.png"><img src="/thumb.svg"></a><img src="/responsive.svg" ' +
            'srcset="/responsive.svg 1x, /big.svg?sig=a,b 3x, /medium.svg 2x">' +
            '<img data-original="/lazy.jpg" src="data:image/png;base64,' + png.toString("base64") + '">' +
            '<img src="' + secondary + '/display.png"><a href="/paper.pdf">PDF</a>' +
            '<video controlslist="nodownload" preload="none"><source src="/blocked.mp4"></video><a href="/blocked.mp4">video</a>' +
            '<audio preload="none"><source src="/private-interview.wav" type="audio/wav"></audio>' +
            '<div style="height:30px;background-image:url(/background.svg)"></div>' +
            '<iframe hidden src="/child"></iframe>');
    }
    if (uri === "/child") return res.writeHead(200, { "Content-Type": "text/html" }).end('<img src="/child-image.svg">');
    if (uri === "/wiki/File:Sample.svg") return res.writeHead(200, { "Content-Type": "text/html" }).end(
        '<img src="/never-load.png"><div class="fullImageLink"><a href="/auth.png">Original</a></div>' + " ".repeat(610 * 1024));
    if (uri === "/wiki/File:Auth.svg") return res.writeHead(302, { Location: "/login" }).end();
    if (uri === "/auth.png" && !req.headers.cookie) return res.writeHead(403).end();
    if (uri === "/gone") return res.writeHead(404).end();
    if (uri === "/partial") return res.writeHead(206, { "Content-Type": "application/pdf", "Content-Range": "bytes 0-1/50" }).end("%P");
    if (uri === "/typed-document") return res.writeHead(200, { "Content-Type": "application/pdf" }).end("%PDF-1.5 fixture");
    if (uri === "/listen" || uri === "/missing-audio")
        return res.writeHead(uri === "/listen" ? 200 : 404, { "Content-Type": "audio/wav" }).end(wav);
    if (uri === "/slow-audio") {
        res.writeHead(200, { "Content-Type": "audio/wav" });
        res.write(wav);
        const timer = setTimeout(() => res.end(Buffer.alloc(1024)), 1400);
        res.on("close", () => clearTimeout(timer));
        return;
    }
    if (uri === "/watch") return res.writeHead(200, { "Content-Type": "video/webm" }).end(videoFile);
    if (["/chunk-12","/segment.m4s","/part-of-video","/unidentified-fragment"].includes(uri))
        return res.writeHead(uri === "/part-of-video" ? 206 : 200, { "Content-Type": "video/mp4" }).end("\0\0\0\x10moof\0\0\0\0");
    if (uri === "/wrong-mime") return res.writeHead(200, { "Content-Type": "audio/wav" }).end("<html>Sign in</html>");
    if (uri === "/wrong-media-kind") return res.writeHead(200, { "Content-Type": "video/mp4" }).end(wav);
    if (uri === "/preview-wide.svg" || uri === "/preview-recycled.svg") {
        const color = uri.includes("wide") ? "#253812" : "#a93d22";
        return res.writeHead(200, { "Content-Type": "image/svg+xml" }).end(
            '<svg xmlns="http://www.w3.org/2000/svg" width="1800" height="900"><rect width="1800" height="900" fill="' + color + '"/></svg>');
    }
    if (uri === "/original-redirect.svg") return res.writeHead(302, { Location: "/preview-wide.svg" }).end();
    if (uri === "/login") return res.writeHead(200, { "Content-Type": "text/html" }).end("<html>Sign in</html>");
    if (uri === "/paper.pdf") {
        res.writeHead(200, { "Content-Type": "application/pdf" });
        res.write(pdf.subarray(0, 1100));
        return setTimeout(() => res.end(pdf.subarray(1100)), 20);
    }
    if (uri === "/slow.pdf") {
        res.writeHead(200, { "Content-Type": "application/pdf" });
        res.write(pdf.subarray(0, 1024));
        let part = 0;
        const timer = setInterval(() => {
            if (++part === 5) { clearInterval(timer); res.end(); }
            else res.write(pdf.subarray(part * 1024, (part + 1) * 1024));
        }, 180);
        res.on("close", () => clearInterval(timer));
        return;
    }
    if (uri.endsWith(".svg")) return res.writeHead(200, { "Content-Type": "image/svg+xml", "Content-Length": svg.length }).end(svg);
    return res.writeHead(200, { "Content-Type": "image/png", "Content-Length": png.length }).end(png);
});

const profile = await fs.mkdtemp(path.join(os.tmpdir(), "stealth-resource-fixture-"));
const executable = process.env.EDGE_PATH || path.join(process.env["ProgramFiles(x86)"], "Microsoft/Edge/Application/msedge.exe");
const browser = spawn(executable, ["--headless", "--disable-gpu", "--no-first-run", "--disable-background-networking",
    "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank"], { windowsHide: true, stdio: "ignore" });
const exit = once(browser, "exit");
let socket;
try {
    const until = Date.now() + 25000;
    let port;
    while (!port && Date.now() < until) {
        try { port = (await fs.readFile(path.join(profile, "DevToolsActivePort"), "utf8")).split(/\s+/)[0]; }
        catch { await delay(100); }
    }
    assert(port, "Headless browser did not start");
    const targets = await (await fetch("http://127.0.0.1:" + port + "/json/list")).json();
    socket = new WebSocket(targets.find(x => x.type === "page").webSocketDebuggerUrl);
    await once(socket, "open");
    let nextId = 0;
    const pending = new Map();
    socket.addEventListener("message", event => {
        const data = JSON.parse(event.data);
        pending.get(data.id)?.(data);
    });
    function cdp(method, params = {}) {
        const id = ++nextId;
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => { pending.delete(id); reject(Error("Timeout in " + method)); }, 15000);
            pending.set(id, result => {
                pending.delete(id); clearTimeout(timer);
                if (result.error) reject(Error(method + ": " + result.error.message));
                else resolve(result.result);
            });
            socket.send(JSON.stringify({ id, method, params }));
        });
    }
    async function pageValue(expression, contextId) {
        const result = await cdp("Runtime.evaluate", { expression, contextId, awaitPromise: true, returnByValue: true });
        assert(!result.exceptionDetails, result.exceptionDetails?.exception?.description);
        return result.result.value;
    }
    async function navigate(route) {
        await cdp("Page.navigate", { url: primary + route });
        for (let i = 0; i < 120; i++) {
            const state = await cdp("Runtime.evaluate", { expression: "location.pathname + document.readyState" });
            if (state.result.value === route + "complete") break;
            await delay(30);
        }
        const tree = await cdp("Page.getFrameTree");
        const { executionContextId } = await cdp("Page.createIsolatedWorld", { frameId: tree.frameTree.frame.id, worldName: "CollectionFixture" });
        return executionContextId;
    }
    let context = await navigate("/");
    async function scan(source = null, limit = 256, known = [], matchVideo = false) {
        const result = await cdp("Runtime.evaluate", { contextId: context, expression: scanCode + "(" + JSON.stringify(source) + "," + limit + "," + thumbnailCode + "," + JSON.stringify(known) + "," + matchVideo + ")",
            returnByValue: true, awaitPromise: true });
        assert(!result.exceptionDetails);
        return result.result.value;
    }
    async function transfer(address, readBody = false, allowDescription = false, networkMedia = false, playerId = 0, afterOpen) {
        const created = await cdp("Runtime.evaluate", { contextId: context, expression: transferCode });
        const id = created.result.objectId;
        async function invoke(method, ...args) {
            return cdp("Runtime.callFunctionOn", { objectId: id, functionDeclaration: "function(...a){return this." + method + "(...a)}",
                arguments: args.map(value => ({ value })), awaitPromise: true, returnByValue: true });
        }
        try {
            const meta = await invoke("open", address, allowDescription, networkMedia, networkMedia || playerId !== 0, playerId);
            if (meta.exceptionDetails) return { denied: true };
            const info = meta.result.value;
            if (info.error || info.description || !readBody) return info;
            if (afterOpen) await afterOpen();
            const blocks = [Buffer.from(info.prefix, "base64")];
            for (;;) {
                const next = await invoke("read");
                assert(!next.exceptionDetails);
                const value = next.result.value;
                if (value?.error) return value;
                if (!value) break;
                const block = Buffer.from(value, "base64");
                assert(block.length <= 192 * 1024);
                blocks.push(block);
            }
            return { info, body: Buffer.concat(blocks), blocks: blocks.length };
        } finally { await invoke("close"); await cdp("Runtime.releaseObject", { objectId: id }); }
    }
    const before = requestLog.length;
    const initial = await scan();
    const keys = initial.items.map(x => x.addresses[0]);
    assert.equal(keys.filter(k => k === primary + "/auth.png").length, 1);
    assert(keys.includes(primary + "/big.svg?sig=a,b"));
    assert(keys.includes(primary + "/background.svg"));
    assert(keys.includes(primary + "/paper.pdf"));
    assert.equal(initial.items.find(x => x.addresses[0] === primary + "/lazy.jpg").width, 0);
    assert(!keys.includes(primary + "/child-image.svg"));
    assert(!keys.includes(primary + "/blocked.mp4"));
    assert(initial.items.some(item => item.kind === "Audio" && item.addresses[0] === primary + "/private-interview.wav"));
    assert(initial.items.find(x => x.addresses[0].endsWith("/auth.png")).thumbnail);
    assert(initial.items.find(x => x.addresses[0].endsWith("/auth.png")).original);
    assert(initial.items.find(x => x.addresses[0].endsWith("/auth.png")).declaredOriginal);
    assert(initial.items.find(x => x.addresses[0].endsWith("/lazy.jpg")).original);
    assert.equal(initial.items.find(x => x.addresses[0].endsWith("/background.svg")).original, false);
    const responsive = initial.items.find(x => x.addresses[0] === primary + "/big.svg?sig=a,b");
    assert(responsive.original && !responsive.declaredOriginal);
    assert.deepEqual(responsive.addresses, ["/big.svg?sig=a,b", "/medium.svg", "/responsive.svg"].map(x => primary + x));
    assert.deepEqual(requestLog.slice(before), [], "discovery or thumbnail preview started a request");
    const { frameTree } = await cdp("Page.getResourceTree");
    const cachedImage = frameTree.resources.find(entry => entry.url === secondary + "/display.png" && entry.type === "Image");
    assert(cachedImage && cachedImage.contentSize > 0);
    await cdp("Page.enable");
    const cachedBody = await cdp("Page.getResourceContent", { frameId: frameTree.frame.id, url: cachedImage.url });
    assert.deepEqual(Buffer.from(cachedBody.content, cachedBody.base64Encoded ? "base64" : "utf8"), png);
    await cdp("Page.disable");
    assert.deepEqual(requestLog.slice(before), [], "reading an already displayed image started a request");
    const blob = await cdp("Runtime.evaluate", { expression: "(()=>{const i=new Image();i.src=URL.createObjectURL(new Blob([new Uint8Array(" +
        JSON.stringify([...png]) + ")],{type:'image/png'}));document.body.append(i);return i.decode().then(()=>i.src)})()",
        awaitPromise: true, returnByValue: true });
    assert.equal((await scan(blob.result.value)).items.length, 1);
    assert.deepEqual((await transfer(blob.result.value, true)).body, png);
    await cdp("Runtime.evaluate", { expression: "fetch('/typed-document').then(r => r.arrayBuffer())", awaitPromise: true });
    const declaredMime = (await cdp("Runtime.evaluate", {
        expression: "performance.getEntriesByType('resource').find(e=>e.name.endsWith('/typed-document')).contentType"
    })).result.value;
    if (declaredMime === "application/pdf")
        assert((await scan()).items.some(i => i.kind === "Document" && i.addresses[0] === primary + "/typed-document"));
    // Create a short, independently encoded playable file as a normal page
    // would. The later XHR has no matching element, file extension or link.
    videoFile = Buffer.from(await pageValue(`(async () => {
        const canvas = document.createElement("canvas"); canvas.width = canvas.height = 32;
        const context = canvas.getContext("2d"), stream = canvas.captureStream(12);
        const recorder = new MediaRecorder(stream, {mimeType:"video/webm;codecs=vp8"});
        const result = new Promise((resolve,reject) => { const chunks=[];
            recorder.ondataavailable=e=>chunks.push(e.data); recorder.onerror=reject;
            recorder.onstop=async()=>{const data=new Uint8Array(await new Blob(chunks).arrayBuffer());resolve(btoa(String.fromCharCode(...data)))};
        });
        recorder.start(); context.fillRect(0,0,32,32); await new Promise(resolve=>setTimeout(resolve,100));
        context.fillStyle="red"; context.fillRect(4,4,8,8); await new Promise(resolve=>setTimeout(resolve,150)); recorder.stop();
        const encoded=await result; stream.getTracks().forEach(t=>t.stop()); return encoded;
    })()`), "base64");
    assert(videoFile.subarray(0,4).equals(Buffer.from([0x1a,0x45,0xdf,0xa3])));
    await cdp("Runtime.evaluate", { expression: `Promise.all(["/listen","/chunk-12","/segment.m4s","/missing-audio","/part-of-video"].map(u =>
        fetch(u).then(r=>r.arrayBuffer())).concat(new Promise(resolve=>{const x=new XMLHttpRequest();
        x.open('GET','/watch');x.onloadend=resolve;x.send()})))`, awaitPromise: true });
    await pageValue(`fetch(${JSON.stringify(secondary + "/opaque-audio")},{mode:'no-cors'}).then(r=>r.arrayBuffer()).then(b=>b.byteLength)`);
    const networkEvidence = (await cdp("Runtime.evaluate", { expression: `performance.getEntriesByType("resource")
        .filter(e=>e.name.endsWith("/listen")||e.name.endsWith("/watch")).map(e=>[e.name,e.contentType,e.responseStatus])`, returnByValue:true })).result.value;
    const beforeNetworkScan = requestLog.length;
    const networkRows = (await scan()).items;
    assert(networkRows.some(i => i.kind === "Audio" && i.networkMedia && i.addresses[0] === primary + "/listen"), JSON.stringify(networkEvidence));
    assert(networkRows.some(i => i.kind === "Video" && i.networkMedia && i.addresses[0] === primary + "/watch"), JSON.stringify(networkEvidence));
    assert(!networkRows.some(i => i.addresses[0] === secondary + "/opaque-audio"));
    for (const name of ["chunk-12","segment.m4s","missing-audio","part-of-video"])
        assert(!networkRows.some(i => i.addresses[0] === primary + "/" + name), name);
    assert.equal(requestLog.length, beforeNetworkScan, "discovery sent a request for a completed fetch/XHR");
    assert.deepEqual((await transfer(primary + "/listen", true, false, true)).body, wav);
    assert.deepEqual((await transfer(primary + "/watch", true, false, true)).body, videoFile);
    await pageValue(`(()=>{const v=document.createElement('video');v.id='context-video';v.preload='none';
        v.src='/watch';document.body.append(v)})()`);
    const exactVideo = (await scan(primary + "/watch#t=1", 1, [], true)).items;
    assert.equal(exactVideo.length, 1);
    assert(exactVideo[0].kind === 'Video' && exactVideo[0].playerId > 0 && exactVideo[0].addresses[0] === primary + '/watch');
    assert.deepEqual((await transfer(exactVideo[0].addresses[0], true, false, false, exactVideo[0].playerId)).body, videoFile);
    await pageValue("document.getElementById('context-video').controlsList.add('nodownload')");
    assert.equal((await scan(primary + '/watch', 1, [], true)).items.length, 0);
    await pageValue("document.getElementById('context-video').remove()");
    assert.equal((await scan(primary + '/watch', 1, [], true)).items.length, 0);
    console.log("PASS exact selected video, full WebM bytes, opt-out and stale selection");
    assert.equal((await transfer(primary + "/unidentified-fragment", false, false, true)).error, "type");
    assert.equal((await transfer(primary + "/wrong-mime", false, false, true)).error, "type");
    assert.equal((await transfer(primary + "/wrong-media-kind", false, false, true)).error, "type");
    await pageValue("globalThis.fixtureSignals=0;globalThis.fixtureSignal=()=>++fixtureSignals;" + watchCode + "('fixtureSignal')", context);
    await pageValue(`(async()=>{const a=document.createElement('audio');a.id='policy-player';a.preload='none';
        a.src='/listen';document.body.append(a);const i=new Image();i.id='watch-image';i.setAttribute('data-full-src','/first.svg');
        i.src='/thumb.svg';document.body.append(i);await i.decode()})()`);
    const selectedPlayer = (await scan()).items.find(i => i.addresses[0] === primary + "/listen");
    assert(selectedPlayer.playerId > 0);
    await delay(700);
    await pageValue("globalThis.fixtureSignals=0",context);
    await pageValue("document.getElementById('watch-image').setAttribute('data-full-src','/second.svg')");
    await delay(700);
    assert((await pageValue("fixtureSignals",context)) > 0, "changing only the photo's original did not refresh the pane");
    await pageValue("globalThis.fixtureSignals=0",context);
    await pageValue("document.getElementById('policy-player').controlsList.add('nodownload')");
    const beforeBlocked = requestLog.length;
    assert.equal((await transfer(selectedPlayer.addresses[0], true, false, false, selectedPlayer.playerId)).error, "restricted");
    assert.equal((await transfer(selectedPlayer.addresses[0], true, false, true)).error, "restricted");
    await delay(700);
    assert((await pageValue("fixtureSignals",context)) > 0, "changing only download permission did not refresh the pane");
    assert.equal(requestLog.length, beforeBlocked, "a retained selection sent a request after the site disabled downloading");
    await pageValue("globalThis.fixtureSignal_stop();globalThis.fixtureSignals=0",context);
    await pageValue("const changingPlayer=document.getElementById('policy-player');changingPlayer.controlsList.remove('nodownload');changingPlayer.src='/slow-audio'");
    const midstream = (await scan()).items.find(i => i.addresses[0] === primary + "/slow-audio");
    const beforeSlow = requestLog.filter(e=>e[1]==="/slow-audio").length;
    assert.equal((await transfer(midstream.addresses[0], true, false, false, midstream.playerId, () =>
        pageValue("setTimeout(()=>document.getElementById('policy-player').controlsList.add('nodownload'),75)"))).error, "restricted");
    assert.equal(requestLog.filter(e=>e[1]==="/slow-audio").length, beforeSlow+1);
    await pageValue("changingPlayer.controlsList.remove('nodownload');changingPlayer.src='/listen';changingPlayer.remove()");
    assert.deepEqual((await transfer(selectedPlayer.addresses[0], true, false, false, selectedPlayer.playerId)).body, wav);
    await delay(700);
    assert.equal(await pageValue("fixtureSignals",context), 0, "closed pane retained a resource watcher");
    console.log("PASS retained and in-flight media respect a new opt-out, no blocked GET, ordinary virtual removal works, watcher updates and detaches");
    await pageValue(`(()=>{const v=document.createElement('video'); v.id='opaque-player';
        v.src=URL.createObjectURL(new MediaSource()); v.preload='none'; document.body.append(v)})()`);
    assert(!(await scan()).items.some(i => i.networkMedia), "ambiguous player tracks entered the direct-file list");
    await pageValue("document.getElementById('opaque-player').remove()");
    console.log("PASS authorized opaque-name fetch WAV / XHR WebM, exact saved bytes, excluded opaque, partial, fragment, protected-player and false-MIME responses");

    await pageValue(`(()=>{const a=document.createElement('a'); a.href='/original-redirect.svg';
        const i=new Image();i.id='recycled';i.src='/preview-wide.svg';a.append(i);document.body.append(a);return i.decode()})()`);
    const galleryRow = (await scan()).items.find(i => i.addresses[0] === primary + "/original-redirect.svg");
    assert(galleryRow.original && galleryRow.width === 1800 && galleryRow.height === 900 && galleryRow.previewId > 0);
    const beforePreviews = requestLog.length;
    const preview = item => pageValue(thumbnailCode + "(" + item.previewId + "," + JSON.stringify(item.loaded) + ",true)", context);
    const expandedImage = Buffer.from(await preview(galleryRow), "base64");
    assert.equal(expandedImage.toString("ascii", 1, 4), "PNG");
    assert.equal(expandedImage.readUInt32BE(16), 1024);
    assert.equal(expandedImage.readUInt32BE(20), 512);
    assert(expandedImage.length <= 1024*1024);
    const refreshed = (await scan(null, 256, [galleryRow.previewId])).items.find(i => i.addresses[0] === galleryRow.addresses[0]);
    assert.equal(refreshed.previewId, galleryRow.previewId);
    assert.equal(refreshed.thumbnail, "");
    assert.equal(requestLog.length, beforePreviews, "expanded preview or rescan fetched the original");
    await pageValue("const reused=document.getElementById('recycled'); reused.src='/preview-recycled.svg'; reused.decode()");
    const reusedRow = (await scan()).items.find(i => i.addresses[0] === galleryRow.addresses[0]);
    assert.notEqual(reusedRow.previewId, galleryRow.previewId);
    assert.equal(await preview(galleryRow), "");
    const replacement = Buffer.from(await preview(reusedRow), "base64");
    assert(replacement.length > 0 && !replacement.equals(expandedImage));
    assert.equal((await transfer(primary + "/original-redirect.svg")).finalAddress, galleryRow.loaded);
    console.log("PASS expanded 1024×512 in-memory preview, same-document thumbnail reuse, no original prefetch, safe recycled elements and redirect identity");
    assert.equal((await scan(primary + "/thumb.svg")).items.length, 1);
    assert.equal((await scan("file:///not-a-page-resource.png")).items.length, 0);
    console.log("PASS responsive candidates, signed commas, duplicate/iframe exclusion, CSS, zero-request previews and targeted selection");
    const auth = await transfer(primary + "/auth.png", true);
    assert.deepEqual(auth.body, png);
    assert(requestLog.some(e => e[1] === "/auth.png" && e[2]));
    assert.deepEqual((await transfer(secondary + "/allowed.png", true)).body, png);
    assert((await transfer(secondary + "/denied.png")).denied);
    assert(requestLog.filter(e => e[1] === "/denied.png" || e[1] === "/allowed.png").every(e => !e[2]));
    assert.equal((await transfer(primary + "/gone")).status, 404);
    assert.equal((await transfer(primary + "/login")).error, "type");
    assert.equal((await transfer(primary + "/partial")).error, "http");
    assert.equal((await transfer(primary + "/wiki/File:Sample.svg")).error, "type");
    const declared = await transfer(primary + "/wiki/File:Sample.svg", false, true);
    assert.equal(declared.description.length, 512 * 1024);
    assert(declared.description.includes('class="fullImageLink"'));
    assert(!requestLog.some(e => e[1] === "/never-load.png"));
    assert.equal((await transfer(primary + "/wiki/File:Auth.svg", false, true)).error, "type");
    const document = await transfer(primary + "/paper.pdf", true);
    assert.deepEqual(document.body, pdf);
    assert.equal(document.info.length, null);
    assert(document.blocks > 4);
    const slow = await transfer(primary + "/slow.pdf", true);
    assert(slow.blocks >= 3 && slow.body.equals(pdf.subarray(0, 5120)), "slow connections must release partial blocks");
    console.log("PASS same-origin HttpOnly authentication, CORS, no cross-origin cookies, 404, login page, partial response and chunked PDF equality");
    await cdp("Runtime.evaluate", { expression: "for(let i=0;i<420;i++){const el=new Image();el.dataset.src='/lazy-'+i+'.png';document.body.append(el)}" });
    const many = await scan();
    assert.equal(many.items.length, 256);
    assert.equal(many.truncated, true);
    const expanded = await scan(null, 1024);
    assert(expanded.items.some(i => i.addresses[0] === primary + "/lazy-419.png"));
    assert.equal(expanded.truncated, false);
    assert(!requestLog.some(e => e[1].startsWith("/lazy-")));
    await cdp("Runtime.evaluate", { expression:
        "document.body.replaceChildren();const f=document.createDocumentFragment();for(let i=0;i<4300;i++){const a=document.createElement('a');a.href='/large/'+i+'.pdf';f.append(a)}document.body.append(f);" });
    const started = Date.now(), largest = await scan(null, 4096);
    assert.equal(largest.items.length, 4096);
    assert(largest.truncated && largest.items[4095].addresses[0] === primary + "/large/4095.pdf");
    assert(!requestLog.some(e => e[1].startsWith("/large/")));
    console.log("PASS 4,096 of 4,300 declared documents in " + (Date.now() - started) + " ms with no download requests");
    context = await navigate("/strict");
    const strict = await transfer(primary + "/blocked-by-csp.png");
    assert(strict.denied);
    assert(!requestLog.some(e => e[1] === "/blocked-by-csp.png"));
    const inline = await transfer("data:image/png;base64," + png.toString("base64"), true);
    assert.deepEqual(inline.body, png);
    const original = "<svg>" + "A".repeat(16378) + "你+好 %" + "</svg>";
    const percent = await transfer("data:image/svg+xml," + encodeURIComponent(original), true);
    assert.deepEqual(percent.body, Buffer.from(original));
    console.log("PASS expanding a dynamic 420-image gallery, protected media exclusions, untouched lazy resources, page CSP and inline originals");
    if (process.argv.includes("--live-commons")) {
        const live = "https://commons.wikimedia.org/wiki/File:Mountain_lake_in_Alps.jpg";
        await cdp("Page.navigate", { url: live });
        let original;
        for (let i = 0; i < 200 && !original; i++) {
            const answer = await cdp("Runtime.evaluate", { expression: "document.querySelector('.fullImageLink > a[href]')?.href" });
            original = answer.result.value;
            if (!original) await delay(100);
        }
        assert(original, "Public file page did not expose its original");
        const { frameTree } = await cdp("Page.getFrameTree");
        context = (await cdp("Page.createIsolatedWorld", { frameId: frameTree.frame.id, worldName: "CollectionFixture" })).executionContextId;
        const description = await transfer(live, false, true);
        assert(description.description.includes(original.replaceAll("&", "&amp;")) || description.description.includes(original));
        const saved = await transfer(original, true);
        assert.equal(saved.info.mime, "image/jpeg");
        assert(saved.body.subarray(0, 3).equals(Buffer.from([255, 216, 255])));
        console.log("PASS live Commons declared original, " + saved.body.length + " JPEG bytes via browser CORS");
    }
    await cdp("Browser.close").catch(() => {});
} finally {
    socket?.close();
    if (browser.exitCode === null && browser.signalCode === null) browser.kill();
    await exit;
    for (const server of servers) { server.closeAllConnections(); server.close(); }
    await fs.rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
}
