"use strict";

const assert = require("node:assert/strict");
const { createHash } = require("node:crypto");
const { request } = require("node:http");
const { tmpdir } = require("node:os");
const { mkdtemp, open, readFile, rm, writeFile } = require("node:fs/promises");
const { join } = require("node:path");
const { test } = require("node:test");
const { setTimeout: delay } = require("node:timers/promises");
const { runInNewContext } = require("node:vm");
const { avcMime, byteRange, createFixtureServer, indexFragments, timeFragments } = require("./native-serve.cjs");

function box(type, ...parts) {
    const bytes = Buffer.concat(parts);
    const header = Buffer.alloc(8);
    header.writeUInt32BE(bytes.length + header.length);
    header.write(type, 4, 4, "ascii");
    return Buffer.concat([header, bytes]);
}

function track(codec, type) {
    const description = box("stsd", Buffer.alloc(8), box(codec, ...type));
    return box("trak", box("mdia", box("minf", box("stbl", description))));
}

function initialization(codec = "avc1", ...extra) {
    const video = track(codec, [Buffer.alloc(78), box("avcC", Buffer.from([1, 100, 0, 40]))]);
    const audio = track("mp4a", [Buffer.alloc(28)]);
    return Buffer.concat([box("ftyp"), box("moov", video, audio, ...extra)]);
}

test("recognizes locally produced AVC/AAC initialization and rejects protection and malformed atoms", () => {
    assert.equal(avcMime(initialization()), 'video/mp4; codecs="avc1.640028,mp4a.40.2"');
    assert.throws(() => avcMime(initialization("encv")));
    assert.throws(() => avcMime(initialization("avc1", box("pssh"))));
    assert.throws(() => avcMime(initialization().subarray(0, -3)));
});

test("byte ranges support MSE reads and ordinary media inspection", () => {
    assert.deepEqual(byteRange(undefined, 60), { from: 0, to: 59, partial: false });
    assert.deepEqual(byteRange("bytes=8-19", 60), { from: 8, to: 19, partial: true });
    assert.deepEqual(byteRange("bytes=45-", 60), { from: 45, to: 59, partial: true });
    assert.deepEqual(byteRange("bytes=-4", 60), { from: 56, to: 59, partial: true });
    assert.deepEqual(byteRange("bytes=50-100", 60), { from: 50, to: 59, partial: true });
    for (const invalid of ["bytes=-0", "bytes=60-", "bytes=20-10", "bytes=0-1,3-4", "bytes=0-99999999999999999"]) {
        assert.equal(byteRange(invalid, 60), null);
    }
});

test("fragment byte boundaries and timing require a keyframe in each fragment", async t => {
    const folder = await mkdtemp(join(tmpdir(), "uap-mse-index-"));
    t.after(() => rm(folder, { recursive: true, force: true }));
    const init = initialization();
    const fragment = Buffer.concat([box("moof"), box("mdat", Buffer.from([1, 2, 3]))]);
    const payload = Buffer.concat([init, fragment, fragment, box("mfra")]);
    const filename = join(folder, "clip.mp4");
    await writeFile(filename, payload);
    const file = await open(filename, "r");
    const index = await indexFragments(file, payload.length);
    await assert.rejects(() => indexFragments(file, payload.length - 1));
    await file.close();
    assert.deepEqual(index.initialization, { from: 0, to: init.length - 1 });
    assert.deepEqual(index.ranges, [{ from: init.length, to: init.length + fragment.length - 1 },
        { from: init.length + fragment.length, to: init.length + 2 * fragment.length - 1 }]);
    const packets = index.ranges.map((range, i) =>
        ({ codec_type: "video", pos: range.to, flags: "K__", dts_time: i * 2, pts_time: i * 2 + 0.083333 }));
    assert.deepEqual(timeFragments(index.ranges, packets, 4).map(item => item.at), [0.083333, 2.083333]);
    assert.throws(() => timeFragments(index.ranges, packets.slice(0, -1), 4));
    assert.throws(() => timeFragments(index.ranges, packets.toReversed(), 4));
});

function http(origin, pathname, options = {}, body) {
    return new Promise((resolve, reject) => {
        const req = request(origin + pathname, options, async response => {
            const chunks = [];
            for await (const chunk of response) chunks.push(chunk);
            resolve({ status: response.statusCode, headers: response.headers, body: Buffer.concat(chunks) });
        });
        req.on("error", reject);
        req.end(body);
    });
}

test("the local server publishes byte-identical media and limits result collection to the fixture origin", async t => {
    const folder = await mkdtemp(join(tmpdir(), "uap-mse-server-"));
    const filename = join(folder, "clip.mp4");
    const payload = Buffer.alloc(1024 * 1024, "x");
    payload.fill("uap", 1024, 1027);
    await writeFile(filename, payload);
    const file = await open(filename, "r");
    const { size, mtimeMs } = await file.stat();
    const expected = createHash("sha256").update(payload).digest("hex");
    const metadata = { id: "animation", url: "/animation.mp4", sha256: expected };
    const server = createFixtureServer([{ file, size, mtimeMs, metadata }]);
    t.after(async () => {
        await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
        await file.close();
        await rm(folder, { recursive: true, force: true });
    });
    await new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", resolve);
    });
    const origin = `http://127.0.0.1:${server.address().port}`;
    assert.deepEqual(JSON.parse((await http(origin, "/native-fixtures.json")).body), [metadata]);
    assert.equal((await http(origin, "/animation.mp4", { method: "HEAD" })).headers["content-length"], String(size));
    const range = await http(origin, "/animation.mp4", { headers: { Range: "bytes=1024-1026" } });
    assert.equal(range.status, 206);
    assert.equal(String(range.body), "uap");
    assert.equal(range.headers["content-range"], `bytes 1024-1026/${size}`);
    assert.equal((await http(origin, "/animation.mp4", { headers: { Range: "bytes=9-3" } })).status, 416);
    assert.equal((await http(origin, "/animation.mp4", { headers: { Host: "unexpected.test" } })).status, 404);
    assert.equal((await http(origin, "/animation.mp4", { headers: { "Sec-Fetch-Site": "cross-site" } })).status, 404);
    await new Promise((resolve, reject) => {
        const req = request(origin + "/animation.mp4", response => response.once("data", () => { req.destroy(); resolve(); }));
        req.on("error", reject);
        req.end();
    });
    const media = await http(origin, "/animation.mp4");
    assert.equal(createHash("sha256").update(media.body).digest("hex"), expected);
    const result = { version: 1, clip: { id: "animation" }, capturedWallSeconds: 332 };
    const body = JSON.stringify(result);
    const post = allowedOrigin => ({ method: "POST",
        headers: { Origin: allowedOrigin, "Content-Type": "application/json", "Content-Length": Buffer.byteLength(body) } });
    assert.equal((await http(origin, "/native-results.json", post("http://unexpected.test"), body)).status, 400);
    assert.equal((await http(origin, "/native-results.json", post(origin), body)).status, 204);
    assert.deepEqual(JSON.parse((await http(origin, "/native-results.json")).body), [result]);
});

test("browser fixture controls close measurement windows and release the selected source", async t => {
    let source;
    let frameCallback;
    let frames = { totalVideoFrames: 0, droppedVideoFrames: 0 };
    let bufferedRanges = [];
    let clock = 0;
    const media = new EventTarget();
    const page = new EventTarget();
    const removed = [];
    const removedRanges = [];
    const fetchedRanges = [];
    const reports = [];
    const elements = new Map();
    media.dataset = {};
    media.paused = true;
    media.videoWidth = 1920;
    media.videoHeight = 1080;
    media.readyState = 4;
    const buffered = { get length() { return bufferedRanges.length; },
        start: index => bufferedRanges[index][0], end: index => bufferedRanges[index][1] };
    media.buffered = buffered;
    media.play = async () => {
        media.paused = false;
        media.dispatchEvent(new Event("playing"));
    };
    media.pause = () => {
        media.paused = true;
        media.dispatchEvent(new Event("pause"));
    };
    media.load = () => {};
    media.removeAttribute = name => {
        removed.push(name);
        if (name === "data-uap-public-source") delete media.dataset.uapPublicSource;
    };
    media.getVideoPlaybackQuality = () => frames;
    media.requestVideoFrameCallback = callback => { frameCallback = callback; return 1; };
    media.cancelVideoFrameCallback = () => { frameCallback = undefined; };
    let time = 0;
    Object.defineProperty(media, "currentTime", {
        get: () => time,
        set(value) { time = value; media.dispatchEvent(new Event("seeking")); media.dispatchEvent(new Event("seeked")); }
    });
    Object.defineProperty(media, "src", {
        set() {
            time = 0;
            bufferedRanges = [];
            queueMicrotask(() => source.dispatchEvent(new Event("sourceopen")));
        }
    });
    for (const id of ["clip", "play", "pause", "stop", "seek", "position", "save", "status", "results", "native-source"]) {
        const item = new EventTarget();
        item.removeAttribute = () => {};
        elements.set(id, item);
    }
    elements.set("video", media);
    elements.get("clip").value = "animation";
    const document = { getElementById: id => elements.get(id) };
    class MediaSource extends EventTarget {
        static isTypeSupported() { return true; }
        constructor() { super(); this.readyState = "open"; }
        endOfStream() { this.readyState = "ended"; }
        addSourceBuffer() {
            const buffer = new EventTarget();
            buffer.buffered = buffered;
            const done = () => queueMicrotask(() => buffer.dispatchEvent(new Event("updateend")));
            buffer.appendBuffer = data => {
                const fragment = new Uint8Array(data)[0] - 1;
                if (fragment >= 0) {
                    const start = fragment * 2 + 0.083333;
                    const end = start + 2;
                    const prior = bufferedRanges.at(-1);
                    if (!prior || prior[1] < start - 0.000001) bufferedRanges.push([start, end]);
                    else prior[1] = Math.max(prior[1], end);
                }
                done();
            };
            buffer.remove = (from, to) => {
                removedRanges.push([from, to]);
                bufferedRanges = bufferedRanges.flatMap(([start, end]) => end <= from || start >= to ?
                    [[start, end]] : [...(start < from ? [[start, from]] : []), ...(end > to ? [[to, end]] : [])]);
                done();
            };
            return buffer;
        }
    }
    class FixtureUrl extends URL {
        static createObjectURL(value) { source = value; return "blob:fixture"; }
        static revokeObjectURL(value) { removed.push(value); }
    }
    const fragments = Array.from({ length: 165 }, (_, i) => ({ from: 4 + i * 4, to: 7 + i * 4, at: i * 2 + 0.083333 }));
    const clips = ["animation", "cinema"].map(id => ({ id, url: `/${id}.mp4`, mime: "video/mp4",
        duration: 330, width:1920, height:1080, fps:24, sha256:id,
        initialization: { from: 0, to: 3 }, fragments }));
    const fetch = async (url, options) => {
        if (url === "/native-fixtures.json") return { ok: true, json: async () => clips };
        if (url === "/native-results.json") {
            reports.push(JSON.parse(options.body));
            return { ok: true };
        }
        const from = Number(options.headers.Range.split("=")[1].split("-")[0]);
        fetchedRanges.push(from);
        return { status: 206, arrayBuffer: async () => Uint8Array.of(from / 4, 0, 0, 0).buffer };
    };
    const click = id => elements.get(id).dispatchEvent(new Event("click"));
    const emitFrame = (now, mediaTime, presentedFrames, decoded, dropped) => {
        frames = { totalVideoFrames: decoded, droppedVideoFrames: dropped };
        frameCallback(now, { mediaTime, presentedFrames, expectedDisplayTime: now + 4 });
    };
    const until = async (condition, attempts = 50) => {
        for (let attempt = 0; attempt < attempts && !condition(); attempt++) await delay(5);
        assert.ok(condition(), "the expected browser fixture state was not reached");
    };
    const script = await readFile(join(__dirname, "native-probe.js"), "utf8");
    runInNewContext(script, { document, window: page, navigator: { userAgent: "Fixture test" },
        location: { href: "http://127.0.0.1:1234/" }, MediaSource, URL: FixtureUrl, AbortController,
        fetch, performance: { now: () => clock }, setTimeout });
    t.after(() => page.dispatchEvent(new Event("pagehide")));
    await until(() => elements.get("play").disabled === false);
    click("play");
    await until(() => !!frameCallback && !media.paused);
    assert.equal(media.dataset.uapPublicSource, "http://127.0.0.1:1234/animation.mp4");
    assert.deepEqual(removedRanges, []);
    time = 26;
    await until(() => removedRanges.some(([from, to]) => from === 0 && to === 8.083333));
    assert.ok(removedRanges.every(([from]) => from === 0));
    // Chromium can evict buffered data even after having accepted the append.
    // The waiting path must fetch the lost segment again.
    await until(() => fetchedRanges.includes(fragments[24].from));
    const repairing = fragments.find(fragment => fragment.at > 24).from;
    const former = fetchedRanges.filter(from => from === repairing).length;
    assert.equal(former, 1);
    bufferedRanges = [];
    media.dispatchEvent(new Event("waiting"));
    clock += 600;
    await until(() => fetchedRanges.filter(from => from === repairing).length > former);
    media.dispatchEvent(new Event("playing"));
    emitFrame(100, 0, 1, 1, 0);
    emitFrame(600, 0.5, 13, 14, 1);
    click("pause");
    assert.equal(media.paused, true);
    click("save");
    assert.equal(reports.at(-1).longestContinuousWindow.mediaSeconds, 0.5);
    assert.equal(reports.at(-1).longestContinuousWindow.presentationFps, 24);
    assert.equal(reports.at(-1).longestContinuousWindow.droppedFrames, 1);
    elements.get("position").valueAsNumber = 125;
    click("seek");
    assert.equal(media.currentTime, 125);
    await until(() => removedRanges.some(([from, to]) => from === 0 && to === 330));
    elements.get("clip").value = "cinema";
    elements.get("clip").dispatchEvent(new Event("change"));
    await until(() => !!frameCallback && !media.paused);
    assert.deepEqual(reports.slice(0, 2).map(report => report.outcome), ["checkpoint", "source-changed"]);
    assert.equal(reports[1].position, 125);
    assert.equal(media.dataset.uapPublicSource, "http://127.0.0.1:1234/cinema.mp4");
    click("stop");
    assert.equal(reports.at(-1).outcome, "stopped");
    assert.equal(reports.at(-1).clip.id, "cinema");
    assert.equal(frameCallback, undefined);
    assert.equal(media.dataset.uapPublicSource, undefined);
    assert.equal(removed.filter(value => value === "blob:fixture").length, 2);

    click("play");
    await until(() => bufferedRanges[0]?.[1] > 20);
    time = 2;
    media.dispatchEvent(new Event("waiting"));
    const rangeResets = () => removedRanges.filter(([from, to]) => from === 0 && to === 330).length;
    const alreadyReset = rangeResets();
    clock += 1200;
    await delay(145);
    assert.equal(rangeResets(), alreadyReset);
    assert.ok(bufferedRanges.some(([from, to]) => from < time && to > time + 0.18));
    clock += 2500;
    await until(() => rangeResets() > alreadyReset && bufferedRanges[0]?.[1] > 20);
    clock += 4000;
    await until(() => reports.at(-1).outcome === "error");
    assert.match(elements.get("status").textContent, /не восстановил данные/);
    assert.equal(rangeResets(), alreadyReset + 1);
    assert.equal(media.dataset.uapPublicSource, undefined);
});
