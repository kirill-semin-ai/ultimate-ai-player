"use strict";

const { createHash, randomBytes } = require("node:crypto");
const { readFileSync } = require("node:fs");
const { createServer } = require("node:http");
const { join } = require("node:path");
const { Readable } = require("node:stream");
const { pipeline } = require("node:stream/promises");
const { parseArgs } = require("node:util");
const { fileChunks, prepareClip } = require("../mse-probe/native-serve.cjs");

const fixtures = Object.freeze({
    animation: "6e103d6af1a044697d4b99f6b70fa3c60a89e1ca122fdca0aa7f69dc51ad8985",
    cinema: "78ee965daa33cda54627d3f24446330f96920aab2f07d9ab243ac84431792efd"
});
const headers = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; connect-src 'self'; media-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
    "Cross-Origin-Resource-Policy": "same-origin",
    "Referrer-Policy": "no-referrer",
    "X-Content-Type-Options": "nosniff"
};
const sizeOf = part => part.to - part.from + 1;

async function makePlan(clip, seconds) {
    const { initialization, fragments, duration } = clip.metadata;
    const ranges = [{ ...initialization, time: 0, end: 0 }];
    for (const [index, part] of fragments.entries()) {
        if (part.at >= seconds) break;
        ranges.push({ from: part.from, to: part.to, time: part.at, end: fragments[index + 1]?.at ?? duration });
    }
    const hash = createHash("sha256");
    for (const part of ranges) {
        const digest = createHash("sha256");
        for await (const block of fileChunks(clip.file, part.from, part.to)) {
            digest.update(block);
            hash.update(block);
        }
        part.sha256 = digest.digest("hex");
    }
    const stat = await clip.file.stat();
    if (stat.size !== clip.size || stat.mtimeMs !== clip.mtimeMs) throw new Error("Клип изменился во время подготовки.");
    return { parts: ranges, payloadSha256: hash.digest("hex") };
}

function createMirrorServer({ clip, plan, token, publisherToken, maxQueuedBytes = 12 * 1024 * 1024,
    publisherIdleMs = 18_000, automation = false }) {
    if (!/^[a-f0-9]{48}$/.test(token) || !/^[a-f0-9]{48}$/.test(publisherToken) ||
        token === publisherToken || !Number.isSafeInteger(publisherIdleMs) || publisherIdleMs < 1 ||
        !Number.isSafeInteger(maxQueuedBytes) || maxQueuedBytes <= 0 ||
        plan.length < 2 || plan.length > 2500 || plan.some((part, index) =>
            !Number.isSafeInteger(part.from) || !Number.isSafeInteger(part.to) ||
            part.from !== (index ? plan[index - 1].to + 1 : 0) || sizeOf(part) < 1 ||
            part.to >= clip.size || !/^[a-f0-9]{64}$/.test(part.sha256))) {
        throw new Error("Недопустимая конфигурация локального сеанса.");
    }

    const receivePath = new RegExp("^/publish/" + publisherToken + "/(0|[1-9][0-9]{0,3})$");
    const sourcePath = new RegExp("^/source/" + publisherToken + "/(0|[1-9][0-9]{0,3})$");
    const page = readFileSync(join(__dirname, "publisher.html"));
    const script = readFileSync(join(__dirname, "publisher.js"));
    const queue = [];
    const digest = createHash("sha256");
    const transfers = [];
    let state = "open";
    let acceptedBytes = 0;
    let nextPart = 0;
    let forwardedBytes = 0;
    let queuedBytes = 0;
    let peakQueuedBytes = 0;
    let rejectedForPressure = 0;
    let uploading = false;
    let nativeStarted = null;
    let nativeClosed = null;
    let nativeFinished = false;
    let started = null;
    let firstDelivered = null;
    let browser = null;
    let reader;
    let waitingForDrain = false;
    let connected = false;
    let publisherIdle;

    function write(response, status, body, other = {}, head = false) {
        if (body === undefined) return response.writeHead(status, { ...headers, ...other }).end();
        return response.writeHead(status, { ...headers, "Content-Length": body.length, ...other }).end(head ? undefined : body);
    }

    function json(response, value) {
        return write(response, 200, Buffer.from(JSON.stringify(value)), { "Content-Type": "application/json; charset=utf-8" });
    }

    function abort() {
        if (state === "aborted" || nativeFinished) return;
        state = "aborted";
        clearTimeout(publisherIdle);
        queue.length = 0;
        queuedBytes = 0;
        reader?.destroy();
    }

    function watchPublisher() {
        clearTimeout(publisherIdle);
        if (state === "open") publisherIdle = setTimeout(abort, publisherIdleMs).unref();
    }

    function pump() {
        if (!reader || reader.destroyed || waitingForDrain) return;
        while (queue.length) {
            const item = queue.shift();
            queuedBytes -= item.length;
            forwardedBytes += item.length;
            firstDelivered ??= Date.now();
            if (!reader.write(item)) {
                waitingForDrain = true;
                reader.once("drain", () => {
                    waitingForDrain = false;
                    pump();
                });
                return;
            }
        }
        if (state === "finished") reader.end();
    }

    async function acceptPart(request, response, index) {
        const part = plan[index];
        if (state !== "open" || uploading || index !== nextPart || !part) {
            request.resume();
            return write(response, 409);
        }
        const length = sizeOf(part);
        if (request.headers["content-type"] !== "application/octet-stream" ||
            request.headers["content-encoding"] !== undefined ||
            request.headers["content-length"] !== String(length)) {
            request.resume();
            return write(response, 422);
        }
        if (length > maxQueuedBytes) {
            request.resume();
            return write(response, 413);
        }
        if (queuedBytes + (reader?.writableLength ?? 0) + length > maxQueuedBytes) {
            rejectedForPressure++;
            request.resume();
            return write(response, 429, undefined, { "Retry-After": "1" });
        }

        uploading = true;
        request.setTimeout(8000, () => request.destroy());
        const start = performance.now();
        const accepted = Buffer.allocUnsafe(length);
        let offset = 0;
        try {
            for await (const chunk of request) {
                if (offset + chunk.length > length) return write(response, 422);
                chunk.copy(accepted, offset);
                offset += chunk.length;
            }
            if (state !== "open") return write(response, 409);
            if (offset !== length || createHash("sha256").update(accepted).digest("hex") !== part.sha256) {
                return write(response, 422);
            }
            const now = Date.now();
            started ??= now;
            digest.update(accepted);
            acceptedBytes += length;
            nextPart++;
            watchPublisher();
            queue.push(accepted);
            queuedBytes += length;
            peakQueuedBytes = Math.max(peakQueuedBytes, queuedBytes + (reader?.writableLength ?? 0));
            transfers.push({ index, bytes: length, utc: now, mediaSeconds: part.time,
                receiveMs: performance.now() - start });
            pump();
            return write(response, 204);
        } catch {
            abort();
            if (!response.destroyed && !response.headersSent) write(response, 400);
        } finally {
            uploading = false;
        }
    }

    async function browserReport(request, response) {
        const length = Number(request.headers["content-length"]);
        if (request.headers["content-type"] !== "application/json" ||
            !Number.isInteger(length) || length < 1 || length > 1024) {
            request.resume();
            return write(response, 422);
        }
        let raw = "";
        for await (const chunk of request) {
            raw += chunk.toString("utf8");
            if (raw.length > 1024) return write(response, 422);
        }
        let value;
        try { value = JSON.parse(raw); } catch { return write(response, 422); }
        const keys = ["browserFrames", "browserDropped", "browserMediaTime", "startMs", "postMedianMs", "postP95Ms"];
        if (!value || !keys.every(key => typeof value[key] === "number" && Number.isFinite(value[key]) && value[key] >= 0)) {
            return write(response, 422);
        }
        browser = Object.fromEntries(keys.map(key => [key, value[key]]));
        return write(response, 204);
    }

    const server = createServer({ requestTimeout: 10_000, headersTimeout: 5_000, connectionsCheckingInterval: 1000 },
        async (request, response) => {
        try {
            const host = "127.0.0.1:" + server.address().port;
            if (request.headers.host !== host || request.headers["sec-fetch-site"] === "cross-site") return write(response, 404);
            const path = request.url;
            const method = request.method;
            if (method === "POST") {
                if (request.headers.origin !== "http://" + host) return write(response, 404);
                const upload = receivePath.exec(path);
                if (upload) return await acceptPart(request, response, Number(upload[1]));
                if (path === "/report/" + publisherToken) return await browserReport(request, response);
                if (path === "/abort/" + publisherToken) {
                    request.resume();
                    abort();
                    return write(response, 204);
                }
                if (path === "/finish/" + publisherToken) {
                    request.resume();
                    if (state !== "open" || nextPart !== plan.length || uploading) return write(response, 409);
                    state = "finished";
                    clearTimeout(publisherIdle);
                    pump();
                    return write(response, 204);
                }
                return write(response, 404);
            }
            if (path === "/playback/" + token && (method === "GET" || method === "HEAD")) {
                if (request.headers.origin !== undefined || request.headers["sec-fetch-mode"] !== undefined) return write(response, 404);
                if (state === "aborted") return write(response, 410);
                if (request.headers.range !== undefined && request.headers.range !== "bytes=0-") return write(response, 416);
                if (method === "HEAD") return write(response, 200, undefined, { "Content-Type": "video/mp4", "Accept-Ranges": "none" });
                if (connected) return write(response, 409);
                connected = true;
                nativeStarted = Date.now();
                if (started === null) watchPublisher();
                reader = response;
                reader.on("finish", () => { nativeFinished = true; });
                reader.on("close", () => {
                    nativeClosed = Date.now();
                    if (!nativeFinished) abort();
                });
                reader.writeHead(200, { ...headers, "Content-Type": "video/mp4", "Accept-Ranges": "none" });
                reader.flushHeaders();
                return pump();
            }
            if (method !== "GET") return write(response, 404);
            if (path === "/" || automation && path === "/?run=1") return write(response, 200, page, { "Content-Type": "text/html; charset=utf-8" });
            if (path === "/publisher.js") return write(response, 200, script, { "Content-Type": "text/javascript; charset=utf-8" });
            if (path === "/publisher.json") {
                if (request.headers["x-uap-publisher"] !== publisherToken) return write(response, 404);
                const { id, mime, width, height, fps, sha256 } = clip.metadata;
                return json(response, { id, mime, width, height, fps, sha256, automation,
                    parts: plan.map(({ time, end }) => ({ time, end })) });
            }
            if (path === "/status") return json(response, { state, acceptedParts: nextPart, acceptedBytes,
                forwardedBytes, queuedBytes, peakQueuedBytes, rejectedForPressure, fixtureSha256: clip.metadata.sha256,
                payloadSha256: digest.copy().digest("hex"), expectedParts: plan.length, started, firstDelivered,
                nativeStarted, nativeClosed, nativeFinished, transfers, browser });
            const input = sourcePath.exec(path);
            const part = input && plan[Number(input[1])];
            if (!part || state !== "open") return write(response, 404);
            const stat = await clip.file.stat();
            if (stat.size !== clip.size || stat.mtimeMs !== clip.mtimeMs) {
                abort();
                return write(response, 409);
            }
            response.writeHead(200, { ...headers, "Content-Type": "application/octet-stream", "Content-Length": sizeOf(part) });
            await pipeline(Readable.from(fileChunks(clip.file, part.from, part.to), { objectMode: false }), response);
        } catch {
            if (response.headersSent) response.destroy();
            else if (!response.destroyed) write(response, 500);
        }
    });
    server.on("close", () => clearTimeout(publisherIdle));
    return server;
}

async function main() {
    const { values } = parseArgs({ options: {
        kind: { type: "string" }, clip: { type: "string" },
        ffprobe: { type: "string", default: "ffprobe" }, seconds: { type: "string", default: "135" },
        port: { type: "string", default: "0" }, automate: { type: "boolean", default: false }
    } });
    const seconds = Number(values.seconds);
    const port = Number(values.port);
    if (!Object.hasOwn(fixtures, values.kind) || !values.clip || !Number.isInteger(seconds) ||
        seconds < 6 || seconds > 330 || !Number.isInteger(port) || port < 0 || port > 65535) {
        throw new Error("Укажите --kind animation|cinema, --clip и окно --seconds от 6 до 330.");
    }
    const clip = await prepareClip(values.kind, values.clip, values.ffprobe);
    try {
        if (clip.metadata.sha256 !== fixtures[values.kind]) throw new Error("SHA-256 разрешённой фикстуры не совпал.");
        const { parts, payloadSha256 } = await makePlan(clip, seconds);
        const token = randomBytes(24).toString("hex");
        const publisherToken = randomBytes(24).toString("hex");
        const server = createMirrorServer({ clip, plan: parts, token, publisherToken, automation: values.automate });
        server.on("error", error => { console.error(error.message); process.exitCode = 1; });
        server.on("close", () => { void clip.file.close(); });
        server.listen(port, "127.0.0.1", () => {
            const origin = "http://127.0.0.1:" + server.address().port;
            console.log(JSON.stringify({ page: origin + (values.automate ? "/?run=1#" : "/#") + publisherToken,
                playback: origin + "/playback/" + token,
                fixtureSha256: clip.metadata.sha256, payloadSha256, parts: parts.length, mediaSeconds: parts.at(-1).end }));
        });
    } catch (error) {
        await clip.file.close();
        throw error;
    }
}

if (require.main === module) main().catch(error => { console.error(error.message); process.exitCode = 1; });
module.exports = { createMirrorServer };
