"use strict";

const { test } = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { webcrypto } = require("node:crypto");
const path = require("node:path");
const vm = require("node:vm");
const html = "http://www.w3.org/1999/xhtml";

const source = file => readFileSync(path.join(__dirname, "../browser", file), "utf8");
function load(context, file) { return vm.runInContext(source(file), context); }
function page(videos, frames = [], properties = {}) {
    return {
        URL: "https://media.example/watch?v=1",
        baseURI: "https://media.example/watch?v=1",
        defaultView: { getComputedStyle: node => ({ display: "block", visibility: "visible", opacity: "1", ...node.style }) },
        getElementsByTagNameNS: (ns, tag) => (tag === "video" ? videos : frames).filter(item => item.namespaceURI === ns),
        createTreeWalker(root) {
            const elements = (root.elements ?? [])[Symbol.iterator]();
            return { nextNode: () => elements.next().value ?? null };
        },
        ...properties
    };
}
function frame(attributes = {}, properties = {}) {
    return {
        namespaceURI: html,
        contentDocument: null,
        hasAttribute: key => Object.hasOwn(attributes, key),
        getAttribute: key => attributes[key] ?? null,
        getBoundingClientRect: () => ({width: 640, height: 360}),
        getRootNode: () => ({}),
        ...properties
    };
}
function inspector(document) {
    const world = vm.createContext({ URL, URLSearchParams, document, crypto: webcrypto });
    load(world, "public-link.js");
    return () => load(world, "inspect-videos.js");
}
function inspectPage(document) { return inspector(document)(); }
function video(currentSrc, properties = {}) {
    return { namespaceURI: html, currentSrc, paused: false, ended: false, videoHeight: 720, videoWidth: 1280,
        getAttribute: () => null, ...properties };
}

test("both MV3 packages use a user-activated popup with no standing tab or host access", () => {
    for (const browser of ["chromium", "firefox"]) {
        const manifest = JSON.parse(source(browser + "/manifest.json"));
        assert.deepEqual(manifest.permissions.sort(), ["activeTab", "contextMenus", "nativeMessaging", "scripting"]);
        assert.equal(manifest.action.default_popup, "popup.html");
        assert.equal(manifest.host_permissions, undefined);
        assert.equal(manifest.content_scripts, undefined);
        assert.deepEqual(manifest.optional_host_permissions,
            browser === "chromium" ? ["https://archive.org:443/*", "https://video.blender.org:443/*"] : undefined);
        assert.equal(manifest.optional_permissions, undefined);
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
        video(available, {srcObject:{}}), video(available + "?sig=private"), video("")],
        [frame(), frame({}, {contentDocument:page([video("https://media.example/list.m3u8")])})]);
    const result = inspectPage(document);
    assert.deepEqual(Array.from(result.videos, item => item.url), [available, null, null, null, null, null,
        "https://media.example/list.m3u8"]);
    assert.deepEqual(Array.from(result.videos, item => item.reason), [null, "stream", "drm", "stream", "unavailable", "notStarted", null]);
    assert.equal(result.hiddenFrames, true);
    assert.equal(result.pageUrl, "https://media.example/watch?v=1");
    assert.equal(JSON.stringify(result).includes("private"), false);
    document.getElementsByTagNameNS = (_, tag) => tag === "video" ? Array(99).fill(video(available)) : [];
    assert.equal(inspectPage(document).videos.length, 32);
});

test("only unprotected browser-local video with its own same-origin HTTPS declaration offers a public source", () => {
    const declared = (link, properties) => video("blob:https://media.example/opaque", {
        getAttribute: name => name === "data-uap-public-source" ? link : null, ...properties
    });
    const document = page([
        declared("/open/asset.mpd"),
        declared("https://media.example/open/asset.M3U8"),
        declared("http://media.example/open/asset.mp4"),
        declared("https://cdn.example/open/asset.mp4"),
        declared("/open/asset.mp4?height=1080"),
        declared("/open/asset.mp4?"),
        declared("/open/asset.mp4#"),
        declared("/cdn/%2574oken%252fhidden/asset.mp4"),
        declared("/open/asset.html"),
        declared("/open/asset.webm", { mediaKeys:{} }),
        declared("/open/asset.webm", { srcObject:{} }),
        declared("/open/asset.mpd", { currentSrc:"" }),
        declared("/open/asset.mpd", { currentSrc:"https://media.example/known.mp4" })
    ]);
    const result = inspectPage(document);
    assert.deepEqual(Array.from(result.videos, item => item.kind), [
        "published", "published", ...Array(11).fill("video")
    ]);
    assert.deepEqual(Array.from(result.videos, item => item.url), [
        "https://media.example/open/asset.mpd", "https://media.example/open/asset.M3U8",
        ...Array(10).fill(null), "https://media.example/known.mp4"
    ]);
    assert.equal(result.videos[9].reason, "drm");
    assert.equal(result.videos[10].reason, "stream");
    assert.equal(result.videos[11].reason, "notStarted");
    assert.doesNotMatch(JSON.stringify(result), /blob:|opaque|%2574oken/u);

    for (const properties of [
        { URL:"https://media.example/watch?token=hidden" },
        { URL:"http://media.example/watch", baseURI:"http://media.example/watch" },
        { URL:"https://8.8.8.8/watch", baseURI:"https://8.8.8.8/watch" },
        { baseURI:"https://foreign.example/watch" }
    ]) {
        assert.equal(inspectPage(page([declared("/open/asset.mp4")], [], properties)).videos[0].kind, "video");
    }
    for (const attrs of [{ sandbox:"allow-same-origin" }, { srcdoc:"<video>" }]) {
        const child = page([declared("/open/asset.mp4")]);
        const container = page([], [frame(attrs, { contentDocument:child })]);
        assert.equal(inspectPage(container).videos[0].kind, "video");
    }
});

test("the publisher may explicitly offer a same-origin clear MediaSource manifest", () => {
    const declared = (link, properties) => video("blob:https://media.example/owned", {
        getAttribute: name => name === "data-uap-public-source" ? link : null, ...properties
    });
    const result = inspectPage(page([
        declared("/open/film.uap-mse.json"),
        declared("/open/film.json"),
        declared("/open/film.uap-mse.json?signature=1"),
        declared("https://foreign.example/film.uap-mse.json"),
        declared("/open/film.uap-mse.json", { mediaKeys: {} })
    ]));
    assert.deepEqual(Array.from(result.videos, item => item.url), [
        "https://media.example/open/film.uap-mse.json", null, null, null, null
    ]);
    assert.equal(result.videos[0].kind, "published");
    assert.equal(result.videos[4].reason, "drm");
});

test("published source binding changes when the object URL, declaration or element changes", () => {
    let href = "/open/asset.mp4";
    const original = video("blob:https://media.example/first", { getAttribute: () => href });
    const elements = [original];
    const inspect = inspector(page(elements));
    const first = inspect().videos[0].revision;
    assert.ok(first);
    assert.equal(inspect().videos[0].revision, first);
    original.currentSrc = "blob:https://media.example/second";
    const second = inspect().videos[0].revision;
    assert.notEqual(second, first);
    href = "/open/alternative.mp4";
    const third = inspect().videos[0].revision;
    assert.notEqual(third, second);
    elements[0] = { ...original };
    assert.notEqual(inspect().videos[0].revision, third);
});

test("published source requires a same-origin blob and a direct src matching the selected source", () => {
    const local = "blob:https://media.example/local";
    const declared = (currentSrc, src) => video(currentSrc, { src, getAttribute: () => "/open/asset.mp4" });
    const result = inspectPage(page([
        declared(local, local),
        declared(local, ""),
        declared(local, "blob:https://media.example/replacement"),
        declared(local, "https://media.example/replacement.mp4"),
        declared("blob:null/opaque", "blob:null/opaque"),
        declared("blob:https://foreign.example/opaque", "blob:https://foreign.example/opaque"),
        declared("blob:http://media.example/opaque", "blob:http://media.example/opaque"),
        declared("blob:https://media.example:444/opaque", "blob:https://media.example:444/opaque")
    ]));
    assert.deepEqual(Array.from(result.videos, item => item.kind), [
        "published", "published", ...Array(6).fill("video")
    ]);
    assert.deepEqual(Array.from(result.videos.slice(2), item => item.reason), Array(6).fill("stream"));
});

test("refresh can discover a video and an accessible iframe inside nested open shadow roots", () => {
    const lightUrl = "https://media.example/light.webm";
    const shadowUrl = "https://media.example/shadow.webm";
    const nestedUrl = "https://media.example/inside-frame.webm";
    const protectedUrl = "https://media.example/has-drm.webm";
    const svg = "http://www.w3.org/2000/svg";
    const document = page([{namespaceURI:svg, localName:"video"}, video(lightUrl)], [], {
        elements: [{ shadowRoot: null }]
    });
    assert.deepEqual(Array.from(inspectPage(document).videos, item => item.url), [lightUrl]);

    const hiddenHost = { hidden: true };
    const hiddenEmbed = frame({ src:"https://embed.example/hidden", allowfullscreen:"" }, {
        localName:"iframe", getRootNode: () => ({ host:hiddenHost })
    });
    const clippedSlot = { parentElement:{ style:{ opacity:"0" } } };
    const slottedEmbed = frame({ src:"https://embed.example/slotted", allowfullscreen:"" }, {
        localName:"iframe", assignedSlot:clippedSlot
    });
    document.elements.push({ shadowRoot: { elements: [
        { namespaceURI:svg, localName:"video" },
        { localName:"video", ...video(shadowUrl) },
        { shadowRoot: { elements: [
            frame({}, { localName:"iframe", contentDocument:page([video(nestedUrl)]) }),
            { localName:"video", ...video(protectedUrl, { mediaKeys:{} }) },
            hiddenEmbed,
            slottedEmbed
        ] } }
    ] } }, ...Array.from({ length:2200 }, () => ({})));
    const result = inspectPage(document);
    assert.deepEqual(Array.from(result.videos, item => item.url), [lightUrl, shadowUrl, null, nestedUrl]);
    assert.equal(result.videos[2].reason, "drm");
    assert.equal(result.embeds.length, 0);
    assert.equal(inspectPage(page([], [], { elements: Array.from({length:20}, () => ({shadowRoot:{
        elements:[{localName:"video", ...video(shadowUrl)}]
    }})) })).videos.length, 16);
});

test("a fullscreen declaration must refer to the cross-origin iframe destination", () => {
    const url = "https://embed.example/show";
    for (const allow of ["fullscreen 'self'", "fullscreen https://restricted.example", "fullscreen 'none' *",
        "fullscreen https://embed.example; fullscreen 'none'"]) {
        assert.equal(inspectPage(page([], [frame({src:url, allowfullscreen:"", allow})])).embeds.length, 0);
    }
    for (const allow of ["fullscreen", "fullscreen 'src'", "fullscreen *", "autoplay; fullscreen https://embed.example"]) {
        assert.equal(inspectPage(page([], [frame({src:url, allow})])).embeds[0].url, url);
    }
});

test("visible fullscreen cross-origin embed declarations are separate, bounded and deduplicated", () => {
    const a = "https://embed.example/show?id=1";
    const b = "https://embed.example/show?id=2";
    const frames = [
        frame({src:a, allowfullscreen:""}),
        frame({"data-src":"//embed.example/show?id=2", allow:"autoplay; fullscreen"}),
        frame({src:a, allow:"fullscreen"}),
        frame({src:"   ", "data-src":b, allowfullscreen:""}, {contentDocument:page([])}),
        frame({src:"https://embed.example/other", "data-src":b, allowfullscreen:""}),
        frame({src:"https://embed.example/advert", allow:"not-fullscreen"}),
        frame({src:"https://embed.example/disabled", allow:"fullscreen 'none'", allowfullscreen:""}),
        frame({src:"https://embed.example/hidden", allowfullscreen:""}, {hidden:true}),
        frame({src:"https://embed.example/transparent", allowfullscreen:""}, {parentElement:{style:{opacity:"0"}}}),
        frame({src:"https://embed.example/tiny", allowfullscreen:""}, {getBoundingClientRect:()=>({width:0,height:300})}),
        frame({src:"https://embed.example/invisible", allowfullscreen:""}, {style:{visibility:"hidden"}}),
        frame({src:"https://embed.example/hidden2", allowfullscreen:""}, {style:{display:"none"}}),
        frame({src:"https://embed.example/inline", srcdoc:"<video>", allowfullscreen:""}),
        frame({src:"https://embed.example/sandboxed", sandbox:"", allowfullscreen:""}),
        frame({src:"https://media.example/same-origin", allowfullscreen:""}),
        frame({src:"https://embed.example/final", allowfullscreen:""})
    ];
    const result = inspectPage(page([], frames));
    assert.deepEqual(Array.from(result.embeds, item => item.url), [a, b, "https://embed.example/other", "https://embed.example/final"]);
    assert.ok(result.embeds.every(item => item.kind === "embed"));
    assert.equal(result.videos.length, 0);
    // Relative declarations use the actual document base URI, not a guessed host.
    const relative = inspectPage(page([], [frame({"data-src":"/show?id=3", allowfullscreen:""})],
        {baseURI:"https://embed.example/"}));
    assert.equal(relative.embeds[0].url, "https://embed.example/show?id=3");

    // No more than 16 embedded page candidates in a breadth-first traversal.
    const nested = page([], Array.from({length:16}, (_, i) =>
        frame({src:"https://other.example/embed?id=" + i, allowfullscreen:""})));
    const many = [frame({}, {contentDocument:nested}), ...Array.from({length:20}, (_, i) =>
        frame({src:"https://embed.example/embed?id=" + i, allowfullscreen:""}))];
    assert.equal(inspectPage(page([], many)).embeds.length, 16);
    const hiddenNested = frame({}, {hidden:true, contentDocument:nested});
    assert.equal(inspectPage(page([], [hiddenNested])).embeds.length, 0);
});

test("embed inspection preserves distinct hash routes on the same public page", () => {
    const first = "https://embed.example/show?id=3#/episode/42?voice=original";
    const second = "https://embed.example/show?id=3#/episode/43";
    const frames = [frame({src:first, allowfullscreen:""}),
        frame({"data-src":second, allowfullscreen:""}),
        frame({src:first, allowfullscreen:""})];

    const result = inspectPage(page([video("https://cdn.example/clip.mp4#t=9")], frames));
    assert.deepEqual(Array.from(result.embeds, item => item.url), [first, second]);
    assert.equal(result.videos[0].url, "https://cdn.example/clip.mp4");
});

test("sandbox and srcdoc ancestor chains cannot offer standalone embedded pages, but accessible video DOM stays usable", () => {
    for (const blockedAncestor of [{sandbox:"allow-same-origin"}, {srcdoc:"<iframe>"}]) {
        const child = page([video("https://cdn.example/accessible.mp4")], [
            frame({src:"https://embed.example/show?id=1", allowfullscreen:""}),
            frame({}, {contentDocument:page([], [
                frame({src:"https://embed.example/show?id=2", allowfullscreen:""})
            ])})
        ]);
        const result = inspectPage(page([], [frame(blockedAncestor, {contentDocument:child})]));
        assert.equal(result.embeds.length, 0);
        assert.equal(result.videos.length, 1);
        assert.equal(result.videos[0].url, "https://cdn.example/accessible.mp4");
    }
});

test("tiny iframe bounds and tiny ancestor bounds do not qualify as visible player page candidates", () => {
    const url = "https://embed.example/show?id=1";
    const attrs = {src:url, allowfullscreen:""};
    const tooSmall = size => frame(attrs, {getBoundingClientRect:()=>size});
    for (const size of [{width:1,height:1}, {width:159,height:90}, {width:160,height:89}])
        assert.equal(inspectPage(page([], [tooSmall(size)])).embeds.length, 0);
    const minimum = tooSmall({width:160,height:90});
    assert.equal(inspectPage(page([], [minimum])).embeds[0].url, url);
    const nested = page([], [frame(attrs)]);
    const ancestor = frame({}, {getBoundingClientRect:()=>({width:1,height:1}), contentDocument:nested});
    assert.equal(inspectPage(page([], [ancestor])).embeds.length, 0);
});

test("unsafe iframe declarations and opaque, private, numeric or credential-bearing URLs are never offered", () => {
    const valid = "https://embed.example/show?id=1";
    const bad = [
        "about:blank", "blob:https://embed.example/opaque", "javascript:void(0)", "http://127.0.0.1/a",
        "http://192.168.10.1/a", "https://8.8.8.8/embed", "https://[2606:4700:4700::1111]/embed",
        "https://private.local/a", "https://user:pass@embed.example/a", "https://embed.example/a?token=private",
        "https://embed.example/token/opaque/a", "https://embed.example/a?unknown=123",
        "https://embed.example/a?next=https%3A%2F%2Fprivate.local",
        "https://embed.example\\@private.local/a", "https://embed.example/a?sig=private",
        "https://embed.example/show#access_token=private",
        "https://embed.example/show#/%2574oken%252Fprivate",
        "https://embed.example/show#/episode/42?password=private",
        "https://embed.example/show#/episode/42?next=https%3A%2F%2Fprivate.local",
        "https://embed.example/show#password=private?voice=original",
        "https://embed.example/show#code=private&state=/return?x=y",
        "https://embed.example/show#password%3Dprivate",
        "https://embed.example/show#/episode/42?%2570assword=private"
    ];
    // A nonempty src never falls back to data-src, even if it is blocked.
    for (const src of bad) {
        const result = inspectPage(page([], [frame({src, "data-src":valid, allowfullscreen:""})]));
        assert.equal(result.embeds.length, 0, src);
        assert.equal(JSON.stringify(result).includes("private"), false);
    }
    const world = vm.createContext({ URL });
    load(world, "public-link.js");
    assert.equal(world.uaiPublicEmbedUrl("https://0x08080808/embed"), null);
    assert.equal(world.uaiPublicEmbedUrl("https://134744072/embed"), null);
});

function chooser(tabUrl = "https://media.example/watch?v=1", embedded = false, scopeHost = "archive.org") {
    const sent = [], opened = [], elements = new Map();
    const scopePattern = `https://${scopeHost}:443/*`;
    const element = id => {
        if (!elements.has(id)) elements.set(id, {
            disabled: true, selectedIndex: -1, options: [], textContent: "",
            listeners: {},
            add(option) { this.options.push(option); },
            replaceChildren() { this.options = []; this.selectedIndex = -1; },
            addEventListener(type, listener) { this.listeners[type] = listener; },
            click() { if (!this.disabled) this.listeners.click?.(); }
        });
        return elements.get(id);
    };
    const state = {
        tab: { id: 8, url: tabUrl },
        documentId: "doc1",
        pageUrl: "https://media.example/watch?v=1",
        videos: [{kind:"video",url:"https://cdn.example/a.mp4"},
            {kind:"video",url:"https://cdn.example/b.mp4", playing:true}],
        embeds: [{kind:"embed",url:"https://embed.example/show?id=3"}],
        inspectCount: 0,
        closeCount: 0,
        requested: [],
        granted: false,
        willGrant: true,
        nestedFrame: { documentId: "inside-1", frameId: 7, result: true },
        nestedDeclaredUrl: `https://${scopeHost}/embed/episode`,
        nestedVideo: { kind: "video", url: "https://media.example/from-embed.mp4", playing: true },
        nestedReads: 0,
        discoveryProbes: 0,
        beforeInspect: null
    };
    const chrome = {
        tabs: { query: async () => [{...state.tab}] },
        scripting: { executeScript: async details => {
            state.inspectCount++;
            assert.equal(details.target.tabId, 8);
            if (details.target.allFrames) {
                assert.equal(embedded, true);
                assert.equal(state.granted, true);
                assert.equal(details.func.name, "uaiFrameIdentity");
                assert.deepEqual([...details.args], [state.nestedDeclaredUrl, 2, "https://media.example"]);
                assert.equal(details.files, undefined);
                state.discoveryProbes++;
                return state.probeResults ?? [state.nestedFrame];
            }
            if (details.target.documentIds) {
                assert.equal(state.granted, true);
                assert.deepEqual([...details.target.documentIds], [state.nestedFrame.documentId]);
                state.nestedReads++;
                return [{ documentId: state.nestedFrame.documentId, result: {
                    pageUrl: state.nestedDeclaredUrl.split("#")[0], videos: [{ ...state.nestedVideo }], embeds: []
                } }];
            }
            if (state.beforeInspect) await state.beforeInspect();
            return [{documentId:state.documentId, result: {
                pageUrl:state.pageUrl,
                videos:state.videos.map(v => ({...v})),
                embeds:state.embeds.map(v => ({...v})),
                hiddenFrames:false
            }}];
        }},
        permissions: embedded ? {
            contains: async data => {
                assert.deepEqual([...data.origins], [scopePattern]);
                return state.granted;
            },
            request: async data => {
                assert.deepEqual([...data.origins], [scopePattern]);
                state.requested.push(...data.origins);
                state.granted = state.willGrant;
                return state.granted;
            },
            remove: async data => {
                assert.deepEqual([...data.origins], [scopePattern]);
                state.granted = false;
                return true;
            }
        } : undefined,
        runtime: { getManifest: () => embedded ? { optional_host_permissions: [scopePattern] } : {},
            sendMessage: async message => {
                if (message.type === "consume-embed-check") return { recognized: !!state.openedEmbed };
                assert.equal(message.type, "open-embed-check");
                assert.equal(message.tabId, state.tab.id);
                assert.equal(message.sourceUrl, state.tab.url);
                opened.push({ url: message.url, active: true });
                return { opened: true };
            },
            sendNativeMessage: async (host, message) => {
            assert.equal(host, "org.kirill_semin_ai.ultimate_ai_player");
            sent.push({...message}); return { accepted: true };
        }},
        action: { setBadgeText:async () => {}, setTitle:async () => {} }
    };
    const window = { close: () => { state.closeCount++; } };
    const world = vm.createContext({ URL, URLSearchParams, chrome, window, document: { getElementById:element }, Option: class {
        constructor(text, value) { this.text = text; this.value = value; }
    } });
    for (const file of ["public-link.js", "handoff.js", "frame-scope.js", "popup.js"]) load(world, file);
    return { state, sent, opened, element, world, ready: new Promise(resolve => setImmediate(resolve)) };
}

test("only explicit chooser actions send a single URL, stale and protected selections are rejected", async () => {
    const { state, sent, opened, element, world, ready } = chooser();
    await ready;
    assert.deepEqual(sent, []);
    assert.deepEqual(opened, []);
    assert.equal(element("videos").selectedIndex, 1);
    assert.equal(element("open-video").disabled, false);
    assert.equal(element("open-embed").disabled, true);
    await world.openSelection("video");
    assert.deepEqual(sent, [{url:"https://cdn.example/b.mp4"}]);
    assert.match(element("status").textContent, /Адрес передан.*Смотреть/u);
    state.videos[1] = {kind:"video",url:null, reason:"drm"};
    await world.openSelection("video");
    assert.equal(sent.length, 1);
    await world.openSelection("page");
    assert.deepEqual(sent[1], {url:"https://media.example/watch?v=1"});
    state.tab.url += "#episode-2";
    await world.openSelection("page");
    assert.equal(sent.length, 2);
    assert.equal(element("open-page").disabled, true);
});

test("the MediaSource fallback only closes the popup on the selected active tab", async () => {
    const { state, sent, opened, element, ready } = chooser("https://media.example/watch?v=1#/episode/42");
    state.videos = [{kind:"video", url:null, reason:"stream", playing:true}];
    await ready;

    assert.match(element("status").textContent, /MediaSource.*Продолжить в браузере/u);
    assert.equal(element("open-video").disabled, true);
    assert.equal(element("open-page").disabled, false);
    assert.equal(element("continue-browser").disabled, false);
    assert.equal(state.closeCount, 0);
    assert.equal(state.inspectCount, 1);

    element("continue-browser").click();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(state.closeCount, 1);
    assert.equal(state.inspectCount, 1);
    assert.deepEqual(sent, []);
    assert.deepEqual(opened, []);
});

test("only the explicit published action sends a revalidated URL for browser-local video", async () => {
    const { state, sent, opened, element, world, ready } = chooser();
    const url = "https://media.example/open/asset.mpd";
    state.videos = [{ kind:"published", url, revision:"one", playing:true }];
    await ready;
    assert.deepEqual(sent, []);
    assert.equal(element("open-video").hidden, true);
    assert.equal(element("open-published").hidden, false);
    assert.equal(element("open-published").disabled, false);
    assert.match(element("status").textContent, /в отдельном сеансе/u);
    await world.openSelection("video");
    assert.deepEqual(sent, []);

    state.videos[0].revision = "two";
    await world.openSelection("published");
    assert.deepEqual(sent, []);
    assert.match(element("status").textContent, /Источник изменился/u);

    await world.refreshEntries();
    state.videos[0] = { kind:"video", url:null, reason:"drm" };
    await world.openSelection("published");
    assert.deepEqual(sent, []);
    await world.refreshEntries();
    assert.equal(element("open-published").disabled, true);
    assert.equal(element("continue-browser").disabled, false);

    state.videos = [{ kind:"published", url, revision:"three", playing:true }];
    await world.refreshEntries();
    await world.openSelection("published");
    assert.deepEqual(sent, [{ url }]);
    assert.deepEqual(opened, []);
});

test("the browser fallback invalidates a switched tab, changed fragment or pending navigation", async () => {
    for (const changeTab of [
        tab => { tab.id = 9; },
        tab => { tab.url = "https://media.example/watch?v=1#/episode/43"; },
        tab => { tab.pendingUrl = "https://media.example/watch?v=2"; }
    ]) {
        const { state, sent, opened, element, ready } = chooser("https://media.example/watch?v=1#/episode/42");
        state.videos = [{kind:"video", url:null, reason:"stream"}];
        await ready;
        changeTab(state.tab);

        element("continue-browser").click();
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(state.closeCount, 0);
        assert.equal(state.inspectCount, 1);
        assert.equal(element("videos").options.length, 0);
        assert.equal(element("continue-browser").disabled, true);
        assert.equal(element("open-page").disabled, true);
        assert.match(element("status").textContent, /страница изменилась/u);
        assert.deepEqual(sent, []);
        assert.deepEqual(opened, []);
    }
});

test("a non-transferable page still offers a browser-only exit", async () => {
    const { state, sent, opened, element, ready } = chooser("https://media.example/watch?token=example");
    await ready;
    assert.equal(element("continue-browser").disabled, false);
    for (const id of ["refresh", "open-video", "open-embed", "open-page"]) assert.equal(element(id).disabled, true);

    element("continue-browser").click();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(state.closeCount, 1);
    assert.equal(state.inspectCount, 0);
    assert.deepEqual(sent, []);
    assert.deepEqual(opened, []);
});

test("stream format hints use only path suffixes of eligible video URLs", async () => {
    const { state, element, ready } = chooser();
    state.videos = [
        {kind:"video", url:"https://cdn.example/playlist.M3U8?id=1"},
        {kind:"video", url:"https://cdn.example/stream.mpd"},
        {kind:"video", url:"https://cdn.example/video?format=m3u8"},
        {kind:"video", url:"https://cdn.example/private.mpd?token=example"}
    ];
    await ready;
    const options = element("videos").options;
    assert.match(options[0].text, /возможно, HLS/u);
    assert.match(options[1].text, /возможно, DASH/u);
    assert.doesNotMatch(options[2].text, /HLS|DASH/u);
    assert.doesNotMatch(options[3].text, /HLS|DASH|token/u);
});

test("refresh preserves exact available selection and a declared page requires a deliberate browser-only action", async () => {
    const { state, sent, opened, element, world, ready } = chooser();
    await ready;
    state.videos.reverse();
    await world.refreshEntries();
    assert.equal(element("videos").selectedIndex, 0);
    assert.match(element("videos").options[0].text, /cdn.example/u);
    // Embed is listed separately and never selected in place of playable direct media.
    assert.match(element("videos").options[2].text, /Встроенная страница.*embed.example/u);
    element("videos").selectedIndex = 2;
    await world.openSelection("video");
    assert.deepEqual(sent, []);
    await world.openSelection("embed");
    assert.deepEqual(opened, [{url:"https://embed.example/show?id=3", active:true}]);
    assert.deepEqual(sent, []);
    state.embeds[0].url = "https://embed.example/show?id=4";
    await world.openSelection("embed");
    assert.equal(opened.length, 1);
    await world.refreshEntries();
    assert.equal(element("videos").selectedIndex, 0);
    assert.equal(sent.length, 0);
});

test("only browser navigation keeps an embed fragment and a changed route requires reselection", async () => {
    const { state, sent, opened, element, world, ready } = chooser("https://media.example/watch?v=1#/episode/42");
    await ready;
    await world.openSelection("page");
    assert.deepEqual(sent, [{url:"https://media.example/watch?v=1"}]);

    const embed = "https://embed.example/show?id=3";
    const first = embed + "#/episode/42";
    const second = embed + "#/episode/43";
    state.embeds[0].url = first;
    await world.refreshEntries();
    element("videos").selectedIndex = 2;
    await world.openSelection("embed");
    assert.deepEqual(opened, [{url:first, active:true}]);

    state.embeds[0].url = second;
    await world.openSelection("embed");
    assert.equal(opened.length, 1);
    assert.match(element("status").textContent, /Источник изменился/u);
    await world.refreshEntries();
    element("videos").selectedIndex = 2;
    await world.openSelection("embed");
    assert.deepEqual(opened, [{url:first, active:true}, {url:second, active:true}]);
    assert.deepEqual(sent, [{url:"https://media.example/watch?v=1"}]);
});

test("tab switch while inspecting, same-tab episode changes and document replacement prevent dispatch", async () => {
    for (const mutation of [
        state => {state.tab.id = 9;},
        state => {state.tab.url += "#other-episode";},
        state => {state.tab.url = "https://media.example/watch?v=2";},
        state => {state.documentId = "doc2";}
    ]) {
        const { state, sent, opened, world, ready } = chooser();
        await ready;
        state.beforeInspect = async () => mutation(state);
        await world.openSelection("video");
        assert.deepEqual(sent, []);
        assert.deepEqual(opened, []);
    }
    const { state, sent, element, world, ready } = chooser();
    await ready;
    state.beforeInspect = async () => {state.tab.url += "#other-episode";};
    await world.refreshEntries();
    assert.equal(element("videos").options.length, 0);
    assert.equal(element("refresh").disabled, true);
    assert.deepEqual(sent, []);
});

test("refresh and send are serialized, and selection kind/index is rechecked despite async refresh", async () => {
    const { state, sent, opened, element, world, ready } = chooser();
    await ready;
    let resume;
    state.beforeInspect = () => new Promise(resolve => {resume = resolve;});
    const pending = world.refreshEntries();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(element("videos").disabled, true);
    await world.openSelection("video");
    await world.refreshEntries();
    assert.deepEqual(sent, []);
    assert.deepEqual(opened, []);
    state.beforeInspect = null;
    resume();
    await pending;
    // A new row at the previously selected index is not the selected media.
    state.videos.reverse();
    await world.openSelection("video");
    assert.deepEqual(sent, []);
    await world.refreshEntries();
    await world.openSelection("video");
    assert.deepEqual(sent, [{url:"https://cdn.example/b.mp4"}]);
});

test("initially unselected elements expose only public standard declarations", () => {
    const sourceNode = (link, type) => ({
        namespaceURI: html, localName: "source", getAttribute: name => ({ src: link, type })[name] ?? null
    });
    const children = [
        sourceNode("/film.m3u8"), sourceNode("/route", "application/dash+xml"), sourceNode("/login.html"),
        sourceNode("/protected.mp4?token=hidden"), sourceNode("/film.m3u8")
    ];
    const scan = inspectPage(page([
        video("", { children }),
        video("", { src: "blob:https://media.example/private", children }),
        video("", { mediaKeys: {}, children }),
        video("https://cdn.example/current.mp4", { children }),
        video("", { getAttribute: name => name === "src" ? "/chosen.webm" : null, children })
    ]));
    assert.deepEqual(Array.from(scan.videos, entry => [entry.url, entry.reason, !!entry.declared]), [
        ["https://media.example/film.m3u8", null, true], ["https://media.example/route", null, true],
        [null, "stream", false], [null, "drm", false], ["https://cdn.example/current.mp4", null, false],
        ["https://media.example/chosen.webm", null, true]
    ]);
});

test("scoped embed requires one connected visible declaration and a real top-child WindowProxy", () => {
    const url = "https://archive.org/embed/Sintel";
    const view = { length: 1, frames: [{}], getComputedStyle: () => ({}) };
    const active = frame({ src:url, allowfullscreen:"" }, { contentWindow:view.frames[0] });
    const frames = [active];
    const inspect = inspector(page([], frames, { defaultView:view }));
    const first = inspect().embeds[0].scope;
    assert.equal(first.index, 0);
    assert.ok(first.binding);
    assert.equal(inspect().embeds[0].scope.binding, first.binding);
    // A hidden or sandboxed declaration with the same URL is still ambiguous.
    frames.push(frame({ src:url, sandbox:"allow-same-origin" }, {hidden:true}));
    assert.equal(inspect().embeds[0].scope, undefined);
    frames.pop();
    frames[0] = frame({ src:url, allowfullscreen:"" }, { contentWindow:view.frames[0] });
    assert.notEqual(inspect().embeds[0].scope.binding, first.binding);
    frames[0] = frame({ "data-src":url, allowfullscreen:"" }, { contentWindow:view.frames[0] });
    assert.equal(inspect().embeds[0].scope, undefined);
});

test("identity-only frame probe requires position, exact URL, real origin, and direct parent", () => {
    const target = {};
    const root = { frames: [{}, target] };
    const site = "https://media.example";
    const player = "https://archive.org";
    const url = player + "/embed/Sintel";
    const world = vm.createContext({ self:target, parent:root, top:root, origin:player,
        location:{ href:url, origin:player, ancestorOrigins:[site] } });
    load(world, "frame-scope.js");
    assert.equal(world.uaiFrameIdentity(url, 1, site), true);
    assert.equal(world.uaiFrameIdentity(url, 0, site), false);
    assert.equal(world.uaiFrameIdentity(url + "#different", 1, site), false);
    assert.equal(world.uaiFrameIdentity(url, 1, "https://other.example"), false);
    world.origin = "null";
    assert.equal(world.uaiFrameIdentity(url, 1, site), false);
    world.origin = player;
    world.parent = {};
    assert.equal(world.uaiFrameIdentity(url, 1, site), false);
});

test("third-party scan and native handoff need the explicit exact-site grant and matching document", async () => {
    const { state, sent, opened, element, world, ready } = chooser(undefined, true);
    await ready;
    state.embeds = [{ kind:"embed", url:state.nestedDeclaredUrl, scope:{ index:2, binding:"unique" } }];
    await world.refreshEntries();
    element("videos").selectedIndex = 2;
    assert.deepEqual(state.requested, []);
    assert.equal(state.discoveryProbes, 0);
    assert.equal(state.nestedReads, 0);
    state.willGrant = false;
    await world.inspectSelectedEmbed();
    assert.equal(state.nestedReads, 0);
    assert.equal(state.discoveryProbes, 0);
    assert.equal(element("open-embed").disabled, false);
    state.willGrant = true;
    await world.inspectSelectedEmbed();
    assert.equal(state.discoveryProbes, 2);
    assert.equal(state.nestedReads, 1);
    assert.equal(element("videos").selectedIndex, 0);
    assert.match(element("videos").options[0].text, /плеер archive\.org/u);
    assert.deepEqual(sent, []);
    await world.openSelection("video");
    assert.deepEqual(sent, [{ url:state.nestedVideo.url }]);
    state.nestedFrame = { ...state.nestedFrame, documentId:"inside-2" };
    await world.openSelection("video");
    assert.equal(sent.length, 1);
    assert.deepEqual(opened, []);
    await world.revokeFrameAccess();
    assert.equal(state.granted, false);
    assert.equal(element("revoke-frame-access").hidden, true);
    assert.ok(element("videos").options.every(row => !row.text.includes("плеер archive.org")));
});

test("unknown hosts, explicit nonstandard ports, failed probe and ambiguous results stay browser-only", async () => {
    const { state, sent, opened, element, world, ready } = chooser(undefined, true);
    await ready;
    for (const url of ["https://other.example/embed", "https://archive.org:8443/embed/Sintel"]) {
        state.embeds = [{ kind:"embed", url, scope:{ index:2, binding:"unique" } }];
        await world.refreshEntries();
        element("videos").selectedIndex = 2;
        await world.inspectSelectedEmbed();
        assert.equal(state.requested.length, 0);
        await world.openSelection("embed");
        assert.deepEqual(opened.at(-1), { url, active:true });
    }
    state.embeds = [{ kind:"embed", url:state.nestedDeclaredUrl, scope:{ index:2, binding:"unique" } }];
    await world.refreshEntries();
    element("videos").selectedIndex = 2;
    for (const invalid of [[], [state.nestedFrame, { ...state.nestedFrame, frameId:9 }], [{ result:true, frameId:7 }]]) {
        state.probeResults = invalid;
        await world.inspectSelectedEmbed();
        assert.equal(state.nestedReads, 0);
        assert.equal(element("open-embed").disabled, false);
    }
    assert.deepEqual(sent, []);
});



test("standard player presentation parameters do not widen the transferable media URL policy", () => {
    const world = vm.createContext({ URL, URLSearchParams });
    load(world, "public-link.js");
    const plain = "https://video.example/embed/watch.mp4";
    const presentation = plain + "?autoplay=1&muted=false&start=21&end=50s&feature=oembed";
    assert.equal(world.uaiPublicEmbedUrl(presentation + "#/episode/7"), presentation + "#/episode/7");
    assert.equal(world.uaiPublicUrl(plain, true), plain);
    assert.equal(world.uaiPublicUrl(presentation, true), null);
    assert.equal(world.uaiPublishedMediaUrl(presentation), null);
    for (const query of ["autoplay=abc", "feature=other", "start=1234567", "autoplay=1&token=hidden",
        "autoplay=https%3A%2F%2Fprivate.local", "start=7&unknown=1"])
        assert.equal(world.uaiPublicEmbedUrl(plain + "?" + query), null, query);
});

test("labeled public player declarations may be offered without fullscreen but context-bound frames stay excluded", () => {
    const labeled = "https://embed.example/show?controls=1";
    const conventional = "https://different.example/videos/embed/episode";
    const restricted = "https://restricted.example/player/episode";
    const result = inspectPage(page([], [
        frame({src:labeled, title:"Видеоплеер сериала"}),
        frame({src:conventional}),
        frame({src:restricted, title:"Video player", allow:"fullscreen 'none'"}),
        frame({src:"https://ads.example/banner", title:"Advertisement"}),
        frame({src:"blob:https://opaque.example/private", title:"Video"})
    ]));
    assert.deepEqual(Array.from(result.embeds, item => item.url), [labeled, conventional]);
    assert.deepEqual(Array.from(result.videos), []);
    for (const attrs of [{ sandbox:"allow-same-origin" }, { srcdoc:"" }, { credentialless:"" },
        { csp:"default-src 'none'" }, { privatetoken:"" }]) {
        assert.equal(inspectPage(page([], [frame({src:conventional, ...attrs})])).embeds.length, 0);
        const child = page([], [frame({src:conventional})]);
        assert.equal(inspectPage(page([], [frame(attrs, {contentDocument:child})])).embeds.length, 0);
    }
});

function embedWorker() {
    const extensionId = "test-extension";
    const extensionOrigin = "chrome-extension://" + extensionId;
    const sourceUrl = "https://media.example/watch";
    const sender = { id:extensionId, url:extensionOrigin + "/popup.html" };
    const tabs = new Map([[8, { id:8, url:sourceUrl, active:true, windowId:3 }]]);
    const opened = [];
    let now = 0;
    let handler;
    const chrome = {
        runtime: {
            id:extensionId,
            getURL: name => extensionOrigin + "/" + name,
            onInstalled: { addListener() {} },
            onMessage: { addListener(listener) { handler = listener; } }
        },
        contextMenus: { onClicked: { addListener() {} } },
        tabs: {
            async get(id) { return { ...tabs.get(id) }; },
            async create(details) {
                opened.push({ ...details });
                const tab = { ...details, id:8 + opened.length };
                tabs.set(tab.id, tab);
                return { ...tab };
            }
        }
    };
    const world = vm.createContext({ URL, URLSearchParams, chrome, Date:{ now:() => now } });
    for (const file of ["public-link.js", "handoff.js", "background.js"]) load(world, file);
    const send = (message, origin = sender) => new Promise(resolve => {
        if (handler(message, origin, resolve) !== true) resolve(undefined);
    });
    return { send, sender, opened, tabs, advance: delay => { now += delay; } };
}

test("iframe review is launched by the popup only and its context applies once to the exact active child tab", async () => {
    const worker = embedWorker();
    const url = "https://different.example/videos/embed/episode?controls=1#/episode/42";
    const open = { type:"open-embed-check", url, tabId:8, sourceUrl:"https://media.example/watch" };
    for (const sender of [{ ...worker.sender, id:"another-extension" },
        { ...worker.sender, url:"https://media.example/watch" },
        { ...worker.sender, url:"chrome-extension://test-extension/popup.html?other" }]) {
        assert.equal(await worker.send(open, sender), undefined);
    }
    assert.equal(worker.opened.length, 0);

    const mainTab = worker.tabs.get(8);
    mainTab.active = false;
    assert.equal((await worker.send(open)).opened, false);
    mainTab.active = true;
    mainTab.pendingUrl = "https://other.example/new";
    assert.equal((await worker.send(open)).opened, false);
    delete mainTab.pendingUrl;
    for (const changed of [open.sourceUrl + "#episode/3", "https://another.example/watch"]) {
        mainTab.url = changed;
        assert.equal((await worker.send(open)).opened, false);
    }
    mainTab.url = open.sourceUrl;
    assert.equal((await worker.send({ ...open, url:url + "?password=private" })).opened, false);
    assert.equal(worker.opened.length, 0);

    assert.equal((await worker.send(open)).opened, true);
    assert.deepEqual(worker.opened[0], { url, active:true, windowId:3 });
    const check = { type:"consume-embed-check", tabId:9 };
    assert.equal((await worker.send({ ...check, tabId:8 })).recognized, false);
    assert.equal((await worker.send(check, { ...worker.sender, url:"https://different.example" })), undefined);
    assert.equal((await worker.send(check)).recognized, true);
    assert.equal((await worker.send(check)).recognized, false);
});

test("changed fragment, redirect, inactivity, pending navigation, and expiry invalidate iframe review context", async () => {
    const url = "https://different.example/embed/episode#/episode/42";
    const open = { type:"open-embed-check", url, tabId:8, sourceUrl:"https://media.example/watch" };
    const check = { type:"consume-embed-check", tabId:9 };
    for (const mutate of [
        worker => { worker.tabs.get(9).url = url.replace(/42$/, "43"); },
        worker => { worker.tabs.get(9).url = "https://another.example/embed"; },
        worker => { worker.tabs.get(9).active = false; },
        worker => { worker.tabs.get(9).pendingUrl = "https://another.example/embed"; },
        worker => { worker.advance(60_000); }
    ]) {
        const worker = embedWorker();
        assert.equal((await worker.send(open)).opened, true);
        mutate(worker);
        assert.equal((await worker.send(check)).recognized, false);
        worker.tabs.set(9, { url, active:true });
        assert.equal((await worker.send(check)).recognized, false);
    }
});

test("the approved Blender origin independently requires explicit consent and sends only the selected public media", async () => {
    const { state, sent, opened, element, world, ready } = chooser(undefined, true, "video.blender.org");
    await ready;
    state.embeds = [{ kind:"embed", url:state.nestedDeclaredUrl, scope:{ index:2, binding:"unique" } }];
    await world.refreshEntries();
    element("videos").selectedIndex = 2;
    assert.equal(state.nestedReads, 0);
    assert.deepEqual(state.requested, []);
    assert.deepEqual(sent, []);
    await world.inspectSelectedEmbed();
    assert.deepEqual(state.requested, ["https://video.blender.org:443/*"]);
    assert.equal(state.nestedReads, 1);
    assert.deepEqual(sent, []);
    assert.deepEqual(opened, []);
    await world.openSelection("video");
    assert.deepEqual(sent, [{ url:state.nestedVideo.url }]);
});


test("iframe inspection reserves a separate budget for visible and open-shadow players", () => {
    const invalid = Array.from({length: 16}, (_, i) =>
        frame({src:"https://ads.example/embed/" + i, allowfullscreen:""}, {hidden:true}));
    const direct = "https://provider.example/embed/late-player";
    const shadow = "https://provider.example/embed/shadow-player";
    const hiddenChildren = invalid.map(item => ({...item, contentDocument:page([])}));
    const visibleChild = page([video("https://cdn.example/visible.mp4")]);
    const wrapper = page([], [...hiddenChildren, frame({src:direct, allowfullscreen:""}),
        frame({}, {contentDocument:visibleChild})], {elements:[{shadowRoot:{elements:[
            frame({src:shadow, allowfullscreen:""}, {localName:"iframe"})
        ]}}]});
    const result = inspectPage(wrapper);
    assert.deepEqual(Array.from(result.embeds, item => item.url), [direct, shadow]);
    assert.deepEqual(Array.from(result.videos, item => item.url), ["https://cdn.example/visible.mp4"]);
});

test("the larger frame inventory still bounds embed declarations and ignores restricted branches", () => {
    const candidate = "https://provider.example/embed/verified";
    const covered = ["sandbox", "srcdoc", "credentialless", "csp", "privatetoken"].map(name =>
        frame({src:candidate, allowfullscreen:"", [name]:""}));
    const visible = Array.from({length: 64}, (_, i) =>
        frame({src:"https://provider.example/embed/" + i, allowfullscreen:""}));
    const result = inspectPage(page([], [...covered, ...visible]));
    assert.equal(result.embeds.length, 16);
    assert.equal(result.embeds[0].url, "https://provider.example/embed/0");
    assert.ok(!result.embeds.some(item => item.url === candidate));
});
