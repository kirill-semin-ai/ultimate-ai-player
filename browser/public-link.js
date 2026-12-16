"use strict";

function uaiCredentialPath(rawPath) {
    let path = rawPath;
    // Only inspect a decoded copy. Keep the selected public URL byte-for-byte intact.
    for (let i = 0; i < 3 && /%[0-9a-f]{2}/iu.test(path); i++) {
        path = path.replace(/%([0-9a-f]{2})/giu, (_, hex) => String.fromCharCode(parseInt(hex, 16)));
    }
    if (/%[0-9a-f]{2}/iu.test(path)) return true;
    const named = /(?:^|[/?#;&~])(?:auth(?:orization)?|(?:access[-_]?|refresh[-_]?)?token|session(?:[-_]?id)?|jwt|sig(?:nature)?|hmac|hdnea|hdnts|api[-_]?key|policy)(?:[=:/])[^/?#;&~]+/iu;
    const cdnSignature = /(?:^|\/)s--[a-z0-9_-]+--(?:\/|$)/iu;
    const jwt = /(?:^|[/?#;&~=])eyJ[\w-]+\.[\w-]+\.[\w-]+(?:$|[^\w-])/u;
    return named.test(path) || cdnSignature.test(path) || jwt.test(path);
}

// Runs in the extension and in an isolated world for a single user gesture.
// The launcher's DNS, redirect and connection checks still apply to each request.
function uaiPublicUrl(value, media = false) {
    if (typeof value !== "string" || value.length > 8192 ||
        /[\\\s\p{Cc}\p{Cf}]|%0[0ad]/iu.test(value)) return null;
    try {
        const url = new URL(value);
        if (!/^https?:$/u.test(url.protocol) || url.username || url.password || url.port === "0" ||
            uaiCredentialPath(url.pathname)) return null;
        const host = url.hostname.toLowerCase().replace(/\.$/u, "");
        if (host.startsWith("[")) {
            if (!/^\[[23]/u.test(host)) return null;
        } else if (!host.includes(".") || /\.(?:localhost|local|internal)$/u.test(host) ||
            /^(?:0|10|127)\.|^169\.254\.|^192\.168\.|^172\.(?:1[6-9]|2\d|3[01])\./u.test(host)) return null;

        for (const [key, val] of url.searchParams) {
            // A nested redirect can carry its own credentials, unrelated to the visible page.
            if (/(?:^|[^a-z])https?:|^\/\/|^bearer\s|^eyJ[\w-]+\.[\w-]+\./iu.test(val)) return null;
            if (key.length > 80 || /token|auth|session|password|passwd|cookie|credential|secret|signature|api.?key|^x-(?:amz|goog)-|^(?:sig|exp|expires?|policy|key|hdnea|hdnts|jwt|code)$/iu.test(key))
                return null;
            // A discovered player URL can carry a site's short-lived access grants.
            if (media) {
                const numeric = /^(?:id|video_id|height|width|quality|itag)$/iu.test(key) && /^\d{1,15}$/u.test(val);
                const format = /^(?:format|fmt)$/iu.test(key) && /^(?:mp4|mkv|webm|hls|m3u8|dash|mpd)$/iu.test(val);
                if (!numeric && !format) return null;
            }
        }
        url.hash = "";
        return url.href.length <= 8192 ? url.href : null;
    } catch {
        return null;
    }
}

// A declared iframe page is a browser navigation, not a media stream.
// No launcher DNS check precedes it: exclude IP literals altogether and use
// the same conservative query/credential filter as for discovered media.
function uaiPublicEmbedUrl(value) {
    const url = uaiPublicUrl(value, true);
    if (!url) return null;
    const host = new URL(url).hostname;
    return host.startsWith("[") || /^\d+(?:\.\d+){3}$/u.test(host) ? null : url;
}
