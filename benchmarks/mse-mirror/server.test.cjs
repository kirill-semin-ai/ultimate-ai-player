"use strict";

const assert = require("node:assert/strict");
const { createHash, randomBytes } = require("node:crypto");
const { request } = require("node:http");
const { test } = require("node:test");
const { setTimeout: delay } = require("node:timers/promises");
const { createMirrorServer } = require("./server.cjs");

const digest = bytes => createHash("sha256").update(bytes).digest("hex");

function readResponse(origin, pathname, options = {}, body) {
    const chunks = [];
    let bytesReceived = 0;
    let response;
    let failure;
    let req;
    const result = new Promise(resolve => {
        req = request(origin + pathname, options, incoming => {
            response = incoming;
            incoming.on("data", chunk => {
                chunks.push(chunk);
                bytesReceived += chunk.length;
            });
            incoming.on("error", error => { failure = error; });
            incoming.on("close", () => resolve({
                status: incoming.statusCode, headers: incoming.headers, complete: incoming.complete,
                body: Buffer.concat(chunks), failure
            }));
        });
        req.on("error", error => {
            failure = error;
            if (!response) resolve({ complete: false, body: Buffer.concat(chunks), failure });
        });
        req.end(body);
    });
    return { result, bytesReceived: () => bytesReceived, cancel: () => req.destroy() };
}

async function waitForBytes(stream, count) {
    const deadline = performance.now() + 2000;
    while (stream.bytesReceived() < count && performance.now() < deadline) await delay(5);
    assert.ok(stream.bytesReceived() >= count, "The native consumer did not receive the expected bytes.");
}

async function testServer(t, maxQueuedBytes, publisherIdleMs) {
    const parts = [
        Buffer.from("fixture initialization"),
        Buffer.from("first moof+mdat"),
        Buffer.from("second moof+mdat")
    ];
    const payload = Buffer.concat(parts);
    let offset = 0;
    const plan = parts.map((bytes, index) => {
        const from = offset;
        offset += bytes.length;
        return {
            from, to: offset - 1, time: index > 0 ? index - 1 : 0,
            end: index, sha256: digest(bytes)
        };
    });
    const size = payload.length;
    const mtimeMs = 1;
    let diskReads = 0;
    const clip = {
        size, mtimeMs, file: {
            stat: async () => ({ size, mtimeMs }),
            read: async () => { diskReads++; throw new Error("Native delivery must never read the source file."); }
        },
        metadata: {
            id: "cinema", url: "/cinema.mp4", mime: 'video/mp4; codecs="avc1.640028,mp4a.40.2"',
            sha256: digest(payload), duration: 2, fps: 24, width: 1920, height: 1080,
            initialization: plan[0], fragments: plan.slice(1)
        }
    };
    const token = randomBytes(24).toString("hex");
    const publisherToken = randomBytes(24).toString("hex");
    const server = createMirrorServer({ clip, plan, token, publisherToken, maxQueuedBytes,
        publisherIdleMs, automation: false });
    t.after(() => new Promise((resolve, reject) => {
        server.close(error => error ? reject(error) : resolve());
        server.closeAllConnections();
    }));
    await new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", resolve);
    });
    const origin = "http://127.0.0.1:" + server.address().port;
    const playback = "/playback/" + token;
    const get = (path, headers) => readResponse(origin, path, { headers }).result;
    const status = async () => {
        const response = await get("/status");
        assert.equal(response.status, 200);
        return JSON.parse(response.body);
    };
    const control = (action, headers = {}) => readResponse(origin, "/" + action + "/" + publisherToken, {
        method: "POST", headers: { Origin: origin, "Content-Length": 0, ...headers }
    }).result;
    const publish = (index, body = parts[index], { headers = {}, credential = publisherToken } = {}) =>
        readResponse(origin, "/publish/" + credential + "/" + index, {
            method: "POST", headers: { Origin: origin, "Content-Type": "application/octet-stream",
                "Content-Length": body.length, ...headers }
        }, body).result;
    return {
        parts, payload, token, publisherToken, playback, get, status, control, publish,
        native: () => readResponse(origin, playback), diskReads: () => diskReads
    };
}

test("a missing publisher expires the outstanding native request", { timeout: 5000 }, async t => {
    const run = await testServer(t, undefined, 80);
    const output = run.native();
    const result = await output.result;
    assert.equal(result.complete, false);
    assert.equal(result.body.length, 0);
    assert.equal((await run.status()).state, "aborted");
    assert.equal((await run.publish(0)).status, 409);
    assert.equal(run.diskReads(), 0);
});

test("mirror only accepts explicitly bound loopback publishers and a native read capability", { timeout: 5000 }, async t => {
    const run = await testServer(t);
    const zero = run.parts[0];
    assert.equal((await run.get("/status", { Host: "localhost" })).status, 404);
    assert.equal((await run.get("/status", { "Sec-Fetch-Site": "cross-site" })).status, 404);
    assert.equal((await run.get("/publisher.json")).status, 404);
    assert.equal((await run.get("/publisher.json", { "X-UAP-Publisher": run.token })).status, 404);
    const bootstrap = await run.get("/publisher.json", { "X-UAP-Publisher": run.publisherToken });
    assert.equal(bootstrap.status, 200);
    assert.equal(JSON.parse(bootstrap.body).id, "cinema");
    assert.equal(bootstrap.headers["access-control-allow-origin"], undefined);
    assert.ok(!bootstrap.body.includes(run.token) && !bootstrap.body.includes(run.publisherToken));
    assert.equal((await run.get(run.playback, { Origin: "http://unexpected.test" })).status, 404);
    assert.equal((await run.get(run.playback, { "Sec-Fetch-Mode": "navigate" })).status, 404);
    assert.equal((await run.get("/playback/" + run.publisherToken)).status, 404);
    assert.equal((await run.get("/playback/" + randomBytes(24).toString("hex"))).status, 404);
    assert.equal((await run.publish(0, zero, { headers: { Origin: "http://unexpected.test" } })).status, 404);
    assert.equal((await run.publish(0, zero, { headers: { Origin: "null" } })).status, 404);
    assert.equal((await run.publish(0, zero, { credential: run.token })).status, 404);
    assert.equal((await run.publish(0, zero, { credential: randomBytes(24).toString("hex") })).status, 404);
    const current = await run.status();
    assert.equal(current.state, "open");
    assert.equal(current.acceptedParts, 0);
    assert.equal(current.acceptedBytes, 0);
    assert.ok(!JSON.stringify(current).includes(run.token) && !JSON.stringify(current).includes(run.publisherToken));
    assert.equal(run.diskReads(), 0);
});

test("native media contains only verified uploads in order and finishes after explicit EOS", { timeout: 5000 }, async t => {
    const run = await testServer(t);
    const output = run.native();
    assert.equal((await run.publish(1)).status, 409);
    const invalid = Buffer.from(run.parts[0]);
    invalid[0] ^= 1;
    assert.equal((await run.publish(0, invalid)).status, 422);
    assert.equal((await run.publish(0, invalid.subarray(1))).status, 422);
    assert.equal((await run.publish(0, run.parts[0], { headers: { "Content-Encoding": "gzip" } })).status, 422);
    assert.equal((await run.control("finish")).status, 409);
    assert.equal((await run.status()).acceptedParts, 0);
    assert.equal(output.bytesReceived(), 0);

    const duplicate = await Promise.all([run.publish(0), run.publish(0)]);
    assert.deepEqual(duplicate.map(response => response.status).sort(), [204, 409]);
    assert.equal((await run.get(run.playback)).status, 409);
    assert.equal((await run.publish(0)).status, 409);
    assert.equal((await run.publish(1)).status, 204);
    assert.equal((await run.publish(2)).status, 204);
    assert.equal((await run.control("finish")).status, 204);
    const received = await output.result;
    assert.equal(received.status, 200);
    assert.equal(received.complete, true);
    assert.deepEqual(received.body, run.payload);
    assert.equal(run.diskReads(), 0);
    const final = await run.status();
    assert.equal(final.state, "finished");
    assert.equal(final.acceptedParts, run.parts.length);
    assert.equal(final.acceptedBytes, run.payload.length);
    assert.equal(final.payloadSha256, digest(run.payload));
});

test("bounded queue can resume when the native consumer drains it", { timeout: 5000 }, async t => {
    const run = await testServer(t, Buffer.byteLength("fixture initialization"));
    assert.equal((await run.publish(0)).status, 204);
    assert.equal((await run.publish(1)).status, 429);
    const waiting = await run.status();
    assert.equal(waiting.acceptedParts, 1);
    assert.equal(waiting.queuedBytes, run.parts[0].length);
    const output = run.native();
    await waitForBytes(output, run.parts[0].length);
    assert.equal((await run.publish(1)).status, 204);
    await waitForBytes(output, run.parts[0].length + run.parts[1].length);
    assert.equal((await run.publish(2)).status, 204);
    assert.equal((await run.control("finish")).status, 204);
    assert.deepEqual((await output.result).body, run.payload);
    assert.equal(run.diskReads(), 0);
});

test("aborting an incomplete native read never becomes a clean end of stream", { timeout: 5000 }, async t => {
    const run = await testServer(t);
    const output = run.native();
    assert.equal((await run.publish(0)).status, 204);
    await waitForBytes(output, run.parts[0].length);
    assert.equal((await run.control("abort")).status, 204);
    const received = await output.result;
    assert.equal(received.status, 200);
    assert.equal(received.complete, false);
    assert.deepEqual(received.body, run.parts[0]);
    const final = await run.status();
    assert.equal(final.state, "aborted");
    assert.equal(final.acceptedParts, 1);
    assert.ok((await run.publish(1)).status >= 400);
    assert.ok((await run.get(run.playback)).status >= 400);
    assert.equal(run.diskReads(), 0);
});

test("a disconnected native reader ends the session and cannot be replaced midstream", { timeout: 5000 }, async t => {
    const run = await testServer(t);
    const output = run.native();
    assert.equal((await run.publish(0)).status, 204);
    await waitForBytes(output, run.parts[0].length);
    output.cancel();
    assert.equal((await output.result).complete, false);
    const deadline = performance.now() + 2000;
    let state;
    while ((state = (await run.status()).state) !== "aborted" && performance.now() < deadline) await delay(5);
    assert.equal(state, "aborted");
    assert.equal((await run.get(run.playback)).status, 410);
    assert.equal((await run.publish(1)).status, 409);
    assert.equal(run.diskReads(), 0);
});
