"use strict";

const { createServer } = require("node:http");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { spawnSync } = require("node:child_process");
const { width, height, fps, frameCount, markers, references, createFrames, audioFilter } = require("./fixture.cjs");
const { trainModel, neighbours } = require("./model.cjs");

// The loopback server only exposes a synthetic, unencrypted fixture it creates itself.
const { video, heldOut } = createFrames();
const fixture = spawnSync("ffmpeg", [
    "-nostdin", "-hide_banner", "-loglevel", "error",
    "-f", "rawvideo", "-pixel_format", "gray", "-video_size", `${width}x${height}`, "-framerate", "24000/1001", "-i", "pipe:0",
    "-f", "lavfi", "-i", audioFilter, "-map", "0:v:0", "-map", "1:a:0", "-frames:v", String(frameCount),
    "-vf", "scale=in_range=full:out_range=tv,format=yuv420p", "-color_range", "tv", "-colorspace", "bt709",
    "-color_primaries", "bt709", "-color_trc", "bt709", "-c:v", "libx264", "-crf", "14",
    "-profile:v", "baseline", "-level:v", "3.0", "-g", "24", "-c:a", "aac", "-profile:a", "aac_low", "-b:a", "64k",
    "-avoid_negative_ts", "disabled", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"
], { input: video, maxBuffer: 12 * 1024 * 1024, timeout: 30_000, windowsHide: true });

if (fixture.error || fixture.status !== 0) {
    console.error("Не удалось создать тестовый клип с помощью FFmpeg и libx264 из PATH.");
    console.error(fixture.error?.message ?? fixture.stderr.toString());
    process.exitCode = 1;
} else {
    // Measure the AAC lead/lag after muxing. The runtime compares its markers
    // with this separate media-timeline reference as well as with zero.
    const audio = spawnSync("ffmpeg", ["-nostdin", "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
        "-map", "0:a:0", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1"],
    { input: fixture.stdout, maxBuffer: 4 * 1024 * 1024, timeout: 15_000, windowsHide: true });
    if (audio.error || audio.status !== 0) throw new Error("Не удалось измерить эталонные AAC-маркеры.");
    let quiet = 0;
    const encodedAudioOnsets = [];
    for (let offset = 0; offset + 4 <= audio.stdout.length; offset += 4) {
        if (Math.abs(audio.stdout.readFloatLE(offset)) > 0.06) {
            if (quiet > 48_000 * 0.25) encodedAudioOnsets.push(offset / (4 * 48_000));
            quiet = 0;
        } else {
            quiet++;
        }
    }
    if (encodedAudioOnsets.length !== markers.length) throw new Error("Количество эталонных AAC-маркеров изменилось.");
    const avcConfig = fixture.stdout.indexOf("avcC");
    if (avcConfig < 0 || fixture.stdout[avcConfig + 4] !== 1 || avcConfig + 8 > fixture.stdout.length) {
        throw new Error("В синтетическом MP4 не найдена конфигурация AVC.");
    }
    const profile = fixture.stdout.subarray(avcConfig + 5, avcConfig + 8).toString("hex");
    const resources = new Map([
        ["/", ["text/html; charset=utf-8", readFileSync(join(__dirname, "index.html"))]],
        ...["probe.js", "gpu.js", "audio-marker.js"].map(name =>
            [`/${name}`, ["text/javascript; charset=utf-8", readFileSync(join(__dirname, name))]]),
        ["/fixture.mp4", [`video/mp4; codecs="avc1.${profile},mp4a.40.2"`, fixture.stdout]],
        ["/references.bin", ["application/octet-stream", heldOut]],
        ["/fixture.json", ["application/json", Buffer.from(JSON.stringify({ width, height, fps, frameCount, markers, references, encodedAudioOnsets,
            model: { name: "synthetic-luma-residual", weights: trainModel(), neighbours } }))]]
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
