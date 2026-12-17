"use strict";

function uaiDecodeForCredentialCheck(value) {
    // Only inspect a decoded copy. Keep the selected public URL byte-for-byte intact.
    for (let i = 0; i < 3 && /%[0-9a-f]{2}/iu.test(value); i++) {
        value = value.replace(/%([0-9a-f]{2})/giu, (_, hex) => String.fromCharCode(parseInt(hex, 16)));
    }
    return /%[0-9a-f]{2}/iu.test(value) ? null : value;
}

function uaiCredentialPath(path) {
    const named = /(?:^|[/?#;&~])(?:auth(?:orization)?|(?:access[-_]?|refresh[-_]?)?token|session(?:[-_]?id)?|jwt|sig(?:nature)?|hmac|hdnea|hdnts|api[-_]?key|policy)(?:[=:/])[^/?#;&~]+/iu;
    const cdnSignature = /(?:^|\/)s--[a-z0-9_-]+--(?:\/|$)/iu;
    const jwt = /(?:^|[/?#;&~=])eyJ[\w-]+\.[\w-]+\.[\w-]+(?:$|[^\w-])/u;
    return named.test(path) || cdnSignature.test(path) || jwt.test(path);
}

function uaiCredentialQuery(key, value) {
    // A nested redirect can carry its own credentials, unrelated to the visible page.
    return /(?:^|[^a-z])https?:|^\/\/|^bearer\s|^eyJ[\w-]+\.[\w-]+\./iu.test(value) ||
        key.length > 80 || /token|auth|session|password|passwd|cookie|credential|secret|signature|api.?key|^x-(?:amz|goog)-|^(?:sig|exp|expires?|policy|key|hdnea|hdnts|jwt|code)$/iu.test(key);
}

function uaiEmbedQuery(key, value) {
    // These describe the embedded player UI or start position. They are never
    // accepted as extra parameters on a media URL handed to the native host.
    return /^(?:autoplay|mute|muted|loop|controls|playsinline|rel|showinfo)$/iu.test(key) &&
        /^(?:0|1|true|false)$/iu.test(value) ||
        /^(?:start|end|t)$/iu.test(key) && /^\d{1,6}s?$/iu.test(value) ||
        key === "feature" && /^(?:oembed|embed)$/u.test(value);
}

// Runs in the extension and in an isolated world for a single user gesture.
// The launcher's DNS, redirect and connection checks still apply to each request.
function uaiValidatedPublicUrl(value, media) {
    if (typeof value !== "string" || value.length > 8192 ||
        /[\\\s\p{Cc}\p{Cf}]|%0[0ad]/iu.test(value)) return null;
    try {
        const url = new URL(value);
        if (!/^https?:$/u.test(url.protocol) || url.username || url.password || url.port === "0") return null;
        const path = uaiDecodeForCredentialCheck(url.pathname);
        if (path === null || uaiCredentialPath(path)) return null;
        const host = url.hostname.toLowerCase().replace(/\.$/u, "");
        if (host.startsWith("[")) {
            if (!/^\[[23]/u.test(host)) return null;
        } else if (!host.includes(".") || /\.(?:localhost|local|internal)$/u.test(host) ||
            /^(?:0|10|127)\.|^169\.254\.|^192\.168\.|^172\.(?:1[6-9]|2\d|3[01])\./u.test(host)) return null;

        for (const [key, val] of url.searchParams) {
            if (uaiCredentialQuery(key, val)) return null;
            // A discovered player URL can carry a site's short-lived access grants.
            if (media) {
                const numeric = /^(?:id|video_id|height|width|quality|itag)$/iu.test(key) && /^\d{1,15}$/u.test(val);
                const format = /^(?:format|fmt)$/iu.test(key) && /^(?:mp4|mkv|webm|hls|m3u8|dash|mpd)$/iu.test(val);
                if (!numeric && !format && (media !== "embed" || !uaiEmbedQuery(key, val))) return null;
            }
        }
        return url;
    } catch {
        return null;
    }
}

function uaiPublicUrl(value, media = false) {
    const url = uaiValidatedPublicUrl(value, media);
    if (!url) return null;
    url.hash = "";
    return url.href.length <= 8192 ? url.href : null;
}

// A page author can declare a separate media URL for a browser-local video.
function uaiPublishedMediaUrl(value) {
    if (typeof value !== "string" || /[?#]/u.test(value)) return null;
    const url = uaiValidatedPublicUrl(value, true);
    if (!url || url.protocol !== "https:" || url.hostname.startsWith("[") ||
        /^\d+(?:\.\d+){3}$/u.test(url.hostname) || !/\.(?:mp4|webm|m3u8|mpd|uap-mse\.json)$/iu.test(url.pathname)) return null;
    return url.href;
}

// A declared iframe page is a browser navigation, not a media stream.
// No launcher DNS check precedes it: exclude IP literals altogether and use
// the same conservative query/credential filter as for discovered media.
function uaiPublicEmbedUrl(value) {
    const url = uaiValidatedPublicUrl(value, "embed");
    if (!url) return null;
    const host = url.hostname;
    if (host.startsWith("[") || /^\d+(?:\.\d+){3}$/u.test(host) || url.href.length > 8192) return null;

    // Only browser navigation keeps hash routes. Check both the path-like part
    // and form parameters, without changing the fragment used by the page.
    const fragment = uaiDecodeForCredentialCheck(url.hash.slice(1));
    if (fragment === null || uaiCredentialPath(fragment)) return null;
    const queryStart = fragment.indexOf("?");
    const parts = queryStart < 0 ? [fragment] : [fragment.slice(0, queryStart), fragment.slice(queryStart + 1)];
    for (const part of parts) {
        for (const [key, val] of new URLSearchParams(part)) {
            if (val && uaiCredentialQuery(key, val)) return null;
        }
    }
    return url.href;
}
