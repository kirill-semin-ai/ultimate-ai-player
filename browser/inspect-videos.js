"use strict";

(() => {
    // This scan only reads this document and same-origin descendants. Chromium
    // can invoke it separately in a verified, user-approved player document.
    const maxDocuments = 16;
    const visibleDocuments = [{ doc: document, visible: true, embedNavigationAllowed: true }];
    const hiddenDocuments = [];
    const visited = new Set([document]);
    const videos = [];
    const embeds = [];
    const embedUrls = new Set();
    const frameBindings = globalThis.uaiFrameBindings ??= new WeakMap();
    let hiddenFrames = false;
    let remainingShadowElements = 8192;
    let remainingShadowRoots = 16;

    const htmlNamespace = "http://www.w3.org/1999/xhtml";

    function mediaElements(doc) {
        const videos = Array.prototype.slice.call(doc.getElementsByTagNameNS(htmlNamespace, "video"), 0, 32);
        // Enumerate possible frames independently of the 16 accepted embeds.
        // Hidden advertisements and placeholders can precede the actual player.
        const frames = Array.prototype.slice.call(doc.getElementsByTagNameNS(htmlNamespace, "iframe"), 0, 64);
        let remainingShadowFrames = 16;
        let remainingInDocument = 2048;

        // TreeWalker stays within its root. Enter open roots when encountered so
        // even an early shadow host on a large page gets its subtree inspected.
        function scan(root, insideShadow) {
            const walker = doc.createTreeWalker(root, 1); // NodeFilter.SHOW_ELEMENT
            while (remainingInDocument && remainingShadowElements && (videos.length < 32 || remainingShadowFrames > 0)) {
                const element = walker.nextNode();
                if (!element) break;
                remainingInDocument--;
                remainingShadowElements--;
                if (insideShadow && element.namespaceURI === htmlNamespace) {
                    if (element.localName === "video" && videos.length < 32) videos.push(element);
                    else if (element.localName === "iframe" && remainingShadowFrames > 0) {
                        frames.push(element);
                        remainingShadowFrames--;
                    }
                }
                if (element.shadowRoot && remainingShadowRoots > 0) {
                    remainingShadowRoots--;
                    scan(element.shadowRoot, true);
                }
            }
        }

        if (remainingShadowRoots && remainingShadowElements) scan(doc, false);
        return { videos, frames };
    }

    function visibleFrame(frame, doc) {
        try {
            const rect = frame.getBoundingClientRect();
            // Tiny/tracking frames are not useful player page candidates.
            if (!(rect.width >= 160 && rect.height >= 90)) return false;
            let node = frame;
            for (let depth = 0; node && depth < 32; depth++, node = node.assignedSlot ?? node.parentElement ?? node.getRootNode().host) {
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

    function hasPlayerDeclaration(frame, target) {
        const { origin, pathname } = new URL(target);
        const directives = (frame.getAttribute("allow") || "").split(";")
            .map(directive => directive.trim().toLowerCase().split(/\s+/u))
            .filter(parts => parts[0] === "fullscreen");
        if (directives.length) {
            if (directives.length !== 1) return false;
            const [, ...origins] = directives[0];
            return !origins.includes("'none'") && (!origins.length ||
                origins.includes("'src'") || origins.includes("*") || origins.includes(origin));
        }
        if (frame.hasAttribute("allowfullscreen")) return true;
        const label = (frame.getAttribute("title") || frame.getAttribute("aria-label") || "").slice(0, 160);
        return /(?:^|[^\p{L}\p{N}])(?:video|media\s*player|html5\s*player|видео|видеоплеер)(?:$|[^\p{L}\p{N}])/iu.test(label) ||
            /(?:^|\/)(?:embed|player)(?:\/|$)/iu.test(pathname);
    }

    function hasContextRestrictions(frame) {
        return ["sandbox", "srcdoc", "credentialless", "csp", "privatetoken"].some(name => frame.hasAttribute(name));
    }

    function embedDeclaration(frame, doc, allowLazy = true) {
        const src = frame.getAttribute("src");
        const raw = src?.trim() ? src : allowLazy ? frame.getAttribute("data-src") : null;
        if (!raw || raw.length > 8192 || /[\\\s\p{Cc}\p{Cf}]|%0[0ad]/iu.test(raw)) return null;
        try {
            return uaiPublicEmbedUrl(new URL(raw, doc.baseURI).href);
        } catch {
            return null;
        }
    }

    function frameScope(frame, doc, frames, url) {
        const target = new URL(url);
        if (doc !== document || target.protocol !== "https:" || target.port ||
            embedDeclaration(frame, doc, false) !== url ||
            frames.filter(other => embedDeclaration(other, doc) === url).length !== 1) return null;

        const view = doc.defaultView;
        const child = frame.contentWindow;
        if (!child || !view || view.length > 64 || !globalThis.crypto?.getRandomValues) return null;
        for (let index = 0; index < view.length; index++) {
            if (view.frames[index] !== child) continue;
            let binding = frameBindings.get(frame);
            if (binding?.url !== url || binding.window !== child) {
                binding = { url, window: child, id: Array.from(crypto.getRandomValues(new Uint32Array(4))).join("-") };
                frameBindings.set(frame, binding);
            }
            return { index, binding: binding.id };
        }
        return null;
    }

    function declaredMedia(video, doc) {
        const assigned = video.getAttribute("src");
        const sources = assigned?.trim() ? [{ raw: assigned }] :
            Array.from(video.children ?? []).slice(0, 12)
                .filter(node => node.namespaceURI === htmlNamespace && node.localName === "source")
                .map(node => ({ raw: node.getAttribute("src"), type: node.getAttribute("type") }));
        const urls = new Set();
        for (const { raw, type } of sources) {
            if (!raw || raw.length > 8192 || /[\\\s\p{Cc}\p{Cf}]|%0[0ad]/iu.test(raw)) continue;
            try {
                const url = new URL(raw, doc.baseURI);
                const supported = /\.(?:mp4|m4v|webm|mov|ogv|m3u8|mpd)$/iu.test(url.pathname) ||
                    /^(?:video\/(?:mp4|webm|ogg|quicktime)|application\/(?:vnd\.apple\.mpegurl|x-mpegurl|dash\+xml))(?:;|$)/iu.test(type ?? "");
                const safe = supported && uaiPublicUrl(url.href, true);
                if (safe) urls.add(safe);
                if (urls.size === 4) break;
            } catch {
                // Invalid declaration.
            }
        }
        return urls;
    }

    function publishedMedia(video, doc, currentSrc) {
        const raw = video.getAttribute("data-uap-public-source");
        const assignedSrc = video.src;
        if (!raw || raw.length > 8192 || /[\\\s\p{Cc}\p{Cf}?#]|%0[0ad]/iu.test(raw) ||
            (assignedSrc && assignedSrc !== currentSrc) ||
            !uaiPublicUrl(doc.URL) || !globalThis.crypto?.randomUUID) return null;
        try {
            const origin = new URL(doc.URL).origin;
            const url = uaiPublishedMediaUrl(new URL(raw, doc.baseURI).href);
            if (!url || new URL(url).origin !== origin || new URL(currentSrc).origin !== origin) return null;
            // The isolated world survives re-inspection. Only an opaque binding
            // leaves it. The object URL is never a candidate for transfer.
            const bindings = globalThis.uaiPublishedMediaBindings ??= new WeakMap();
            let binding = bindings.get(video);
            if (binding?.doc !== doc || binding.currentSrc !== currentSrc || binding.url !== url) {
                binding = { doc, currentSrc, url, revision: globalThis.crypto.randomUUID() };
                bindings.set(video, binding);
            }
            return { kind: "published", url, revision: binding.revision };
        } catch {
            return null;
        }
    }

    for (let i = 0; i < maxDocuments && (visibleDocuments.length || hiddenDocuments.length); i++) {
        const { doc, visible, embedNavigationAllowed } = visibleDocuments.shift() ?? hiddenDocuments.shift();
        const { videos: elements, frames } = mediaElements(doc);
        for (const video of elements) {
            if (videos.length >= 32) break;
            const currentSrc = video.currentSrc || "";
            const assignedSrc = video.src || video.getAttribute("src") || "";
            const shape = { width: video.videoWidth, height: video.videoHeight, playing: !video.paused && !video.ended };
            let reason = null;
            let url = null;
            if (video.mediaKeys) reason = "drm";
            else if (video.srcObject) reason = "stream";
            else if (currentSrc.startsWith("blob:")) {
                const published = embedNavigationAllowed && publishedMedia(video, doc, currentSrc);
                if (published) {
                    videos.push({ ...published, ...shape });
                    continue;
                }
                reason = "stream";
            } else if (!currentSrc) {
                reason = /^(?:blob|mediastream):/iu.test(assignedSrc) ? "stream" : "notStarted";
                if (reason === "notStarted" && embedNavigationAllowed) {
                    const declared = declaredMedia(video, doc);
                    for (const candidate of declared) {
                        if (videos.length >= 32) break;
                        videos.push({ kind: "video", url: candidate, reason: null, ...shape, playing: false, declared: true });
                    }
                    if (declared.size) continue;
                }
            } else if (!(url = uaiPublicUrl(currentSrc, true))) reason = "unavailable";
            videos.push({ kind: "video", url, reason, ...shape });
        }
        for (const frame of frames) {
            const frameVisible = visible && visibleFrame(frame, doc);
            // Never propose a standalone browser navigation out of a sandboxed
            // or inline srcdoc branch, even if its DOM is same-origin accessible.
            const frameNavigationAllowed = embedNavigationAllowed && !hasContextRestrictions(frame);
            let child = null;
            try {
                child = frame.contentDocument;
            } catch {
                // Inaccessible cross-origin documents are never inspected.
            }
            if (!child) hiddenFrames = true;
            else if (!visited.has(child)) {
                const queue = frameVisible ? visibleDocuments : hiddenDocuments;
                if (queue.length < maxDocuments) {
                    visited.add(child);
                    queue.push({ doc: child, visible: frameVisible, embedNavigationAllowed: frameNavigationAllowed });
                }
            }

            // Query only the declaration in the accessible parent document.
            // Lazy frames may still expose an empty same-origin document; the
            // declaration does not prove which page is currently loaded.
            if (frameVisible && frameNavigationAllowed && embeds.length < 16) {
                const url = embedDeclaration(frame, doc);
                if (!url || embedUrls.has(url)) continue;
                const origin = new URL(url).origin;
                if (origin === new URL(doc.URL).origin || !hasPlayerDeclaration(frame, url)) continue;
                embedUrls.add(url);
                const scope = frameScope(frame, doc, frames, url);
                embeds.push({ kind: "embed", url, ...(scope && { scope }) });
            }
        }
    }
    return { pageUrl: uaiPublicUrl(document.URL), videos, embeds, hiddenFrames };
})();
