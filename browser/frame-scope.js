"use strict";

function uaiFramePermission(entry) {
    if (entry?.kind !== "embed" || !entry.scope?.binding ||
        !Number.isInteger(entry.scope.index) || entry.scope.index < 0 || entry.scope.index >= 64) return null;
    const url = uaiPublicEmbedUrl(entry.url);
    if (!url) return null;
    const { protocol, hostname, port } = new URL(url);
    if (protocol !== "https:" || port || hostname.endsWith(".")) return null;
    // Chromium match patterns without an explicit port also match other ports.
    return "https://" + hostname + ":443/*";
}

function uaiSameFrame(left, right) {
    return !!uaiFramePermission(left) && !!uaiFramePermission(right) &&
        left.url === right.url && left.scope.binding === right.scope.binding &&
        left.scope.index === right.scope.index;
}

// The all-frame pass reads no DOM, returns only a boolean, and relies on
// Chromium to skip unauthorized frames. A browser without that behavior
// retains the standalone-tab action. Only a selected document gets a scan.
function uaiFrameIdentity(url, frameIndex, topOrigin) {
    const ancestors = location.ancestorOrigins;
    return self !== top && parent === top && location.href === url &&
        globalThis.origin === location.origin && ancestors?.length === 1 &&
        ancestors[0] === topOrigin && top.frames[frameIndex] === self;
}

async function uaiLocateFrame(api, tabId, pageUrl, entry) {
    const pattern = uaiFramePermission(entry);
    if (!pattern || !await api.permissions.contains({ origins: [pattern] })) return null;
    const results = await api.scripting.executeScript({
        target: { tabId, allFrames: true },
        world: "ISOLATED",
        func: uaiFrameIdentity,
        args: [entry.url, entry.scope.index, new URL(pageUrl).origin]
    });
    const matches = results.filter(frame => frame.result === true);
    if (matches.length !== 1) return null;
    const match = matches[0];
    return typeof match.documentId === "string" && match.documentId && match.frameId > 0 ? match : null;
}
