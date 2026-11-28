(function watchResources(binding) {
    const key = binding + "_stop";
    const mediaNodes = "img,picture,source,video,audio,a[href],link[as=image]";
    let timer = 0;
    function changed() {
        if (timer) return;
        timer = setTimeout(() => {
            timer = 0;
            globalThis[binding]?.("");
        }, 550);
    }
    function includesResource(node) {
        return node.nodeType === 1 && (node.matches(mediaNodes) || node.querySelector(mediaNodes));
    }
    const mutations = new MutationObserver(records => {
        for (const record of records) {
            if (record.type === "attributes" && record.target.matches?.("img,picture,source,video,audio,a,link") ||
                record.addedNodes.length + record.removedNodes.length > 16 ||
                Array.prototype.some.call(record.addedNodes, includesResource) ||
                Array.prototype.some.call(record.removedNodes, includesResource)) {
                changed();
                return;
            }
        }
    });
    mutations.observe(document, { subtree: true, childList: true, attributes: true,
        attributeFilter: ["href", "src", "srcset", "poster", "download", "type", "media", "as", "controlslist",
            "data-src", "data-lazy-src", "data-srcset", "data-original", "data-full", "data-full-src", "data-zoom-image"] });
    function loaded(event) {
        if (event.target?.matches?.("img,video,audio,source")) changed();
    }
    document.addEventListener("load", loaded, true);
    const responses = new PerformanceObserver(list => {
        if (list.getEntries().some(entry => ["img", "css"].includes(entry.initiatorType) ||
            ["fetch", "xmlhttprequest"].includes(entry.initiatorType) &&
            /^(image\/|audio\/|video\/|application\/(?:pdf|epub\+zip|vnd\.(?:openxmlformats-officedocument\.|oasis\.opendocument\.))|text\/csv)/i.test(entry.contentType || ""))) changed();
    });
    responses.observe({ entryTypes: ["resource"] });
    globalThis[key] = () => {
        mutations.disconnect();
        responses.disconnect();
        document.removeEventListener("load", loaded, true);
        clearTimeout(timer);
        delete globalThis[key];
        delete globalThis[binding];
    };
    return true;
})
