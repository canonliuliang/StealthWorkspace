(function readThumbnail(id, expected, expanded = false) {
    const img = globalThis.__stealthResourcePreviews?.refs.get(id)?.deref();
    if (!img?.complete || !img.naturalWidth || !img.isConnected || img.naturalWidth * img.naturalHeight > (expanded ? 64e6 : 24e6)) return "";
    try {
        const source = img.currentSrc || img.src;
        if (expected.startsWith("inline-image:")) {
            if (source !== globalThis.__stealthInlineResources?.refs.get(expected)?.deref()?.url) return "";
        } else if (source.split("#")[0] !== expected) return "";
        const scale = Math.min(1, (expanded ? 1024 : 256) / Math.max(img.naturalWidth, img.naturalHeight));
        const canvas = document.createElement("canvas");
        canvas.width = Math.max(1, Math.round(img.naturalWidth * scale));
        canvas.height = Math.max(1, Math.round(img.naturalHeight * scale));
        const context = canvas.getContext("2d");
        context.drawImage(img, 0, 0, canvas.width, canvas.height);
        if (expanded) return encodeExpanded();
        context.globalCompositeOperation = "destination-over";
        context.fillStyle = "#fff";
        context.fillRect(0, 0, canvas.width, canvas.height);
        const result = canvas.toDataURL("image/jpeg", .78).split(",")[1];
        return result.length <= 48000 ? result : "";

        async function encodeExpanded() {
            // Encode outside the synchronous scan. Preserve alpha where the
            // preview fits, and cap both the canvas area and transferred bytes.
            try {
                let blob = await new Promise(resolve => canvas.toBlob(resolve, "image/png"));
                if (!blob || blob.size > 1024 * 1024) {
                    context.globalCompositeOperation = "destination-over";
                    context.fillStyle = "#fff";
                    context.fillRect(0, 0, canvas.width, canvas.height);
                    blob = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg", .84));
                }
                if (!blob || blob.size > 1024 * 1024) return "";
                const bytes = new Uint8Array(await blob.arrayBuffer());
                if (typeof bytes.toBase64 === "function") return bytes.toBase64();
                let binary = "";
                for (let i = 0; i < bytes.length; i += 8192)
                    binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
                return btoa(binary);
            } catch { return ""; }
        }
    } catch { return ""; }
})
