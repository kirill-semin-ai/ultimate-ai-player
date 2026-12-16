"use strict";

const { createServer } = require("node:http");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { spawnSync } = require("node:child_process");

// The loopback server only exposes a synthetic, unencrypted fixture it creates itself.
const fixture = spawnSync("ffmpeg", [
    "-nostdin", "-hide_banner", "-loglevel", "error",
    "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001",
    "-map", "0:v:0", "-frames:v", "192", "-an", "-c:v", "libx264",
    "-profile:v", "baseline", "-level:v", "3.0", "-pix_fmt", "yuv420p", "-g", "24",
    "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"
], { maxBuffer: 4 * 1024 * 1024, timeout: 20_000, windowsHide: true });

if (fixture.error || fixture.status !== 0) {
    console.error("Не удалось создать тестовый клип с помощью FFmpeg и libx264 из PATH.");
    console.error(fixture.error?.message ?? fixture.stderr.toString());
    process.exitCode = 1;
} else {
    const avcConfig = fixture.stdout.indexOf("avcC");
    if (avcConfig < 0 || fixture.stdout[avcConfig + 4] !== 1 || avcConfig + 8 > fixture.stdout.length) {
        throw new Error("В синтетическом MP4 не найдена конфигурация AVC.");
    }
    const profile = fixture.stdout.subarray(avcConfig + 5, avcConfig + 8).toString("hex");
    const resources = new Map([
        ["/", ["text/html; charset=utf-8", readFileSync(join(__dirname, "index.html"))]],
        ["/probe.js", ["text/javascript; charset=utf-8", readFileSync(join(__dirname, "probe.js"))]],
        ["/fixture.mp4", [`video/mp4; codecs="avc1.${profile}"`, fixture.stdout]]
    ]);
    const headers = {
        "Cache-Control": "no-store",
        "Content-Security-Policy": "default-src 'none'; script-src 'self'; connect-src 'self'; media-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
        "Cross-Origin-Resource-Policy": "same-origin",
        "Referrer-Policy": "no-referrer",
        "X-Content-Type-Options": "nosniff"
    };
    const server = createServer((request, response) => {
        const authority = `127.0.0.1:${server.address().port}`;
        const asset = request.method === "GET" && request.headers.host === authority && resources.get(request.url);
        if (!asset) {
            response.writeHead(404, headers).end();
            return;
        }
        const [contentType, body] = asset;
        response.writeHead(200, { ...headers, "Content-Type": contentType, "Content-Length": body.length }).end(body);
    });
    server.listen(0, "127.0.0.1", () => console.log(`http://127.0.0.1:${server.address().port}/`));
}
