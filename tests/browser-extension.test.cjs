"use strict";

const { test } = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = file => readFileSync(path.join(__dirname, "../browser", file), "utf8");
function load(context, file) { return vm.runInContext(source(file), context); }
function page(videos, frames = []) {
    return { getElementsByTagName: tag => tag === "video" ? videos : frames };
}
function video(currentSrc, properties = {}) {
    return { currentSrc, paused: false, ended: false, videoHeight: 720, videoWidth: 1280, ...properties };
}

test("both MV3 packages use a user-activated popup with no standing tab or host access", () => {
    for (const browser of ["chromium", "firefox"]) {
        const manifest = JSON.parse(source(browser + "/manifest.json"));
        assert.deepEqual(manifest.permissions.sort(), ["activeTab", "contextMenus", "nativeMessaging", "scripting"]);
        assert.equal(manifest.action.default_popup, "popup.html");
        assert.equal(manifest.host_permissions, undefined);
        assert.equal(manifest.content_scripts, undefined);
    }
});

test("public pages preserve video identifiers and omit fragments, sensitive URLs stay local", () => {
    const world = vm.createContext({ URL });
    load(world, "public-link.js");
    const check = world.uaiPublicUrl;
    assert.equal(check("https://video.example/watch?v=123#details"), "https://video.example/watch?v=123");
    assert.equal(check("https://cdn.example/media?unknown=123", true), null);
    assert.equal(check("https://cdn.example/media?id=123&format=webm", true), "https://cdn.example/media?id=123&format=webm");
    assert.equal(check("https://video.example/watch?next=https%3A%2F%2Fvideo.example%2Flogin"), null);
    assert.equal(check("https://cdn.example/media?height=720", true), "https://cdn.example/media?height=720");
    for (const url of ["file:///video.mp4", "http://127.1/m", "http://[::1]/m", "http://intranet/m",
        "https://private.local/a", "https://name:pass@video.example/a",
        "https://video.example/a?%74oken=private", "https://video.example/a?X-Amz-Credential=private",
        "https://video.example/a\u0001b", "https://video.example/%0a", "https://video.example\\@private.local/m"])
        assert.equal(check(url), null);
});

test("recognized CDN credentials in literal and escaped paths never leave the tab", () => {
    const world = vm.createContext({ URL });
    load(world, "public-link.js");
    for (const path of ["/s--abcdef12--/asset.m3u8", "/cdn/hdnea=expiry~hmac=value/file.mp4",
        "/token/opaque/clip.mp4", "/session_id/opaque/clip.mp4", "/jwt%2Fopaque/clip.mp4",
        "/cdn/%2574oken%252fhidden/clip.mp4", "/cache/part%3Bsig%3Dhidden/file",
        "/eyJhbGciOiJIUzI1NiJ9.eyJleHAiOjF9.signature/v.mp4"]) {
        const url = "https://video.example" + path;
        assert.equal(world.uaiPublicUrl(url, true), null);
        assert.equal(world.uaiPublicUrl(url), null);
    }
    const independentPage = "https://video.example/watch?id=543";
    assert.equal(world.uaiPublicUrl(independentPage), independentPage);
    for (const path of ["/films/token-history.mp4", "/series/a%20new%20day.webm",
        "/cdn/92e943ab7e2b5658ab5d30d7d94bf288/out.m3u8"]) {
        const url = "https://video.example" + path;
        assert.equal(world.uaiPublicUrl(url, true), url);
    }
});

test("inspection returns selected public sources in accessible frames and explains blocked players", () => {
    const available = "https://cdn.example/clip.webm";
    const document = page([video(available), video("blob:movie"), video(available, {mediaKeys:{}}),
        video(available, {srcObject:{}}), video(available + "?sig=private")],
        [{contentDocument:null}, {contentDocument:page([video("https://media.example/list.m3u8")])}]);
    const world = vm.createContext({ URL, document });
    load(world, "public-link.js");
    const result = load(world, "inspect-videos.js");
    assert.deepEqual(Array.from(result.videos, item => item.url), [available, null, null, null, null,
        "https://media.example/list.m3u8"]);
    assert.deepEqual(Array.from(result.videos, item => item.reason), [null, "stream", "drm", "stream", "unavailable", null]);
    assert.equal(result.hiddenFrames, true);
    assert.equal(JSON.stringify(result).includes("private"), false);
    document.getElementsByTagName = tag => tag === "video" ? Array(99).fill(video(available)) : [];
    assert.equal(load(world, "inspect-videos.js").videos.length, 32);
});

test("only explicit chooser actions send a single URL, stale and protected selections are rejected", async () => {
    const sent = [];
    const elements = new Map();
    const element = id => {
        if (!elements.has(id)) elements.set(id, { disabled: true, selectedIndex: -1, add() {}, addEventListener() {} });
        return elements.get(id);
    };
    const tab = { id: 8, url: "https://media.example/watch?v=1" };
    const videos = [{url:"https://cdn.example/a.mp4"}, {url:"https://cdn.example/b.mp4", playing:true}];
    const chrome = {
        tabs: { query: async () => [tab] },
        scripting: { executeScript: async details => {
            assert.equal(details.target.tabId, tab.id);
            assert.equal(details.target.allFrames, undefined);
            return [{ result: {videos: videos.map(v => ({ ...v })), hiddenFrames: false} }];
        }},
        runtime: { sendNativeMessage: async (host, message) => {
            assert.equal(host, "org.kirill_semin_ai.ultimate_ai_player");
            sent.push({...message}); return { accepted: true };
        }},
        action: { setBadgeText:async () => {}, setTitle:async () => {} }
    };
    const world = vm.createContext({ URL, chrome, document: { getElementById:element }, Option: class {} });
    for (const file of ["public-link.js", "handoff.js", "popup.js"]) load(world, file);
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(sent, []);
    assert.equal(element("videos").selectedIndex, 1);
    await world.openSelection(true);
    assert.deepEqual(sent, [{url:"https://cdn.example/b.mp4"}]);
    videos[1] = {url:null, reason:"drm"};
    await world.openSelection(true);
    assert.equal(sent.length, 1);
    await world.openSelection(false);
    assert.deepEqual(sent[1], {url:"https://media.example/watch?v=1"});
    tab.url = "https://media.example/another";
    await world.openSelection(false);
    assert.equal(sent.length, 2);
});
