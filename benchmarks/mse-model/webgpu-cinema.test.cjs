"use strict";

const assert = require("node:assert/strict");
const { once } = require("node:events");
const { request } = require("node:http");
const { test } = require("node:test");
const { createLabServer } = require("./webgpu-cinema.cjs");

async function useServer(t) {
    const server = createLabServer(new Map([["/", ["text/html", Buffer.from("lab")]]]), "test-source-digest");
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    t.after(() => new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve())));
    return `http://127.0.0.1:${server.address().port}`;
}

function send(origin, path, method = "GET", headers = {}, data = "") {
    return new Promise((resolve, reject) => {
        const call = request(origin + path, { method, headers: { ...headers, "Content-Length": Buffer.byteLength(data) } }, response => {
            const chunks = [];
            response.on("data", chunk => chunks.push(chunk));
            response.on("end", () => resolve({ status: response.statusCode, headers: response.headers, text: Buffer.concat(chunks).toString() }));
            response.on("error", reject);
        });
        call.on("error", reject);
        call.end(data);
    });
}

test("isolated launch accepts the explicit autoplay query and exact loopback host", async t => {
    const origin = await useServer(t);
    const page = await send(origin, "/?run=1");
    assert.equal(page.status, 200);
    assert.equal(page.text, "lab");
    assert.match(page.headers["content-security-policy"], /connect-src 'self'/);
    assert.equal((await send(origin, "/?run=2")).status, 404);
    assert.equal((await send(origin, "/", "GET", { Host: "external.example" })).status, 400);
});

test("measurements stay local and retain the selected clip fingerprint", async t => {
    const origin = await useServer(t);
    const type = { "Content-Type": "application/json" };
    const result = JSON.stringify({ clipSha256: "test-source-digest", result: "running", stage: "span-run" });
    assert.equal((await send(origin, "/result")).status, 404);
    assert.equal((await send(origin, "/result", "POST", { ...type, Origin: "https://external.example" }, result)).status, 404);
    assert.equal((await send(origin, "/result", "POST", { ...type, Origin: origin }, "{}")).status, 400);
    assert.equal((await send(origin, "/result", "POST", { ...type, Origin: origin }, result)).status, 204);
    assert.equal((await send(origin, "/result")).text, result);
    assert.equal((await send(origin, "/frame.png", "POST", { Origin: origin, "Content-Type": "image/png" }, "invalid PNG")).status, 400);
});
