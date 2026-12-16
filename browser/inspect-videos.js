"use strict";

(() => {
    // The activeTab grant covers the top page. DOM access to a child requires
    // the browser's same-origin check. Never inject into third-party frames.
    const documents = [{ doc: document, visible: true, embedNavigationAllowed: true }];
    const visited = new Set([document]);
    const videos = [];
    const embeds = [];
    const embedUrls = new Set();
    let hiddenFrames = false;

    function visibleFrame(frame, doc) {
        try {
            const rect = frame.getBoundingClientRect();
            // Tiny/tracking frames are not useful player page candidates.
            if (!(rect.width >= 160 && rect.height >= 90)) return false;
            let node = frame;
            for (let depth = 0; node && depth < 32; depth++, node = node.parentElement) {
                if (node.hidden) return false;
                const style = doc.defaultView.getComputedStyle(node);
                if (style.display === "none" || /^(hidden|collapse)$/u.test(style.visibility) ||
                    style.opacity === "0" || style.contentVisibility === "hidden") return false;
            }
            return !node;
        } catch {
            return false;
        }
    }

    function permitsFullscreen(frame) {
        const directives = (frame.getAttribute("allow") || "").split(";")
            .map(directive => directive.trim().toLowerCase().split(/\s+/u))
            .filter(parts => parts[0] === "fullscreen");
        if (directives.length) return directives.every(parts => !parts.includes("'none'"));
        return frame.hasAttribute("allowfullscreen");
    }

    function declaredEmbed(frame, doc) {
        if (frame.hasAttribute("srcdoc") || frame.hasAttribute("sandbox") || !permitsFullscreen(frame)) return null;
        const src = frame.getAttribute("src");
        const raw = src?.trim() ? src : frame.getAttribute("data-src");
        if (!raw || raw.length > 8192 || /[\\\s\p{Cc}\p{Cf}]|%0[0ad]/iu.test(raw)) return null;
        try {
            const url = uaiPublicEmbedUrl(new URL(raw, doc.baseURI).href);
            return url && new URL(url).origin !== new URL(doc.URL).origin ? url : null;
        } catch {
            return null;
        }
    }

    for (let i = 0; i < documents.length; i++) {
        const { doc, visible, embedNavigationAllowed } = documents[i];
        const elements = doc.getElementsByTagName("video");
        for (let j = 0; j < Math.min(elements.length, 32) && videos.length < 32; j++) {
            const video = elements[j];
            let reason = null;
            let url = null;
            if (video.mediaKeys) reason = "drm";
            else if (video.srcObject || video.currentSrc.startsWith("blob:")) reason = "stream";
            else if (!video.currentSrc) reason = "notStarted";
            else if (!(url = uaiPublicUrl(video.currentSrc, true))) reason = "unavailable";
            videos.push({ kind: "video", url, reason, width: video.videoWidth, height: video.videoHeight, playing: !video.paused && !video.ended });
        }
        const frames = doc.getElementsByTagName("iframe");
        for (let j = 0; j < Math.min(frames.length, 16); j++) {
            const frame = frames[j];
            const frameVisible = visible && visibleFrame(frame, doc);
            // Never propose a standalone browser navigation out of a sandboxed
            // or inline srcdoc branch, even if its DOM is same-origin accessible.
            const frameNavigationAllowed = embedNavigationAllowed &&
                !frame.hasAttribute("sandbox") && !frame.hasAttribute("srcdoc");
            let child = null;
            try {
                child = frame.contentDocument;
            } catch {
                // Inaccessible cross-origin documents are never inspected.
            }
            if (!child) hiddenFrames = true;
            else if (documents.length < 16 && !visited.has(child)) {
                visited.add(child);
                documents.push({ doc: child, visible: frameVisible, embedNavigationAllowed: frameNavigationAllowed });
            }

            // Query only the declaration in the accessible parent document.
            // Lazy frames may still expose an empty same-origin document; the
            // declaration does not prove which page is currently loaded.
            if (frameVisible && frameNavigationAllowed && embeds.length < 16) {
                const url = declaredEmbed(frame, doc);
                if (url && !embedUrls.has(url)) {
                    embedUrls.add(url);
                    embeds.push({ kind: "embed", url });
                }
            }
        }
    }
    return { pageUrl: uaiPublicUrl(document.URL), videos, embeds, hiddenFrames };
})();
