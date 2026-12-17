"use strict";

const { spawnSync } = require("node:child_process");
const { createHash } = require("node:crypto");
const { createReadStream } = require("node:fs");
const { open, readFile, realpath } = require("node:fs/promises");
const { createServer } = require("node:http");
const { join } = require("node:path");
const { parseArgs } = require("node:util");
const { avcMime, indexFragments, timeFragments } = require("../mse-probe/native-serve.cjs");

const builds = {
    "1.25.1": {
        "ort.webgpu.min.mjs": "9c1131d66e5583b76123521a8549aa9aff1e2ed7a03f91de0f6cabe83b839502",
        "ort-wasm-simd-threaded.asyncify.mjs": "e33fd2c326ada1d8f0c9d50f55810de16e9e11fd34b8042dbb6d012f8ef59183",
        "ort-wasm-simd-threaded.asyncify.wasm": "a50a8a64c0ea0e61b7bba2afe9c55946e3f9fe9406885ce0c81e22142e522645"
    },
    "1.31.1": {
        "ort.webgpu.min.mjs": "329cd956772397a1aedd668e911195d39afefb182f6fc14aafa4f08ac8d8f379",
        "ort-wasm-simd-threaded.asyncify.mjs": "59cf781530e1a16df2a291d78798e3ec1152467edaec402d6f9599d85047c302",
        "ort-wasm-simd-threaded.asyncify.wasm": "ca319e9539cd0f1e291cf56074760121eaf39650f5dbf84b6e52c07f4b2944ec"
    }
};
const models = {
    span: ["onnx/2xLiveActionV1_SPAN_490000.onnx", "bfa72f3c6347076aed140d0836cee30c27ea434c047beeaf9466469483836ecc"],
    rife: ["rife/rife_v4.26_heavy.onnx", "418351da11dbb2ea39309fca0f444356e2a403e3854928d119777f9ac772c72f"]
};
const security = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self'; connect-src 'self'; media-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
    "Cross-Origin-Resource-Policy": "same-origin",
    "Referrer-Policy": "no-referrer",
    "X-Content-Type-Options": "nosniff"
};

async function exactFile(file, digest) {
    const bytes = await readFile(file);
    if (createHash("sha256").update(bytes).digest("hex") !== digest) throw new Error("Не совпал SHA-256 ресурса стенда.");
    return bytes;
}

async function prepareClip(filename, ffprobe, start, frames) {
    const file = await open(filename, "r");
    try {
        const { size, mtimeMs } = await file.stat();
        if (size < 16 || size > 1_200_000_000) throw new Error("Для стенда нужен локальный фрагментированный MP4 размером до 1,2 ГБ.");
        const index = await indexFragments(file, size);
        const init = Buffer.alloc(index.initialization.to + 1);
        const { bytesRead } = await file.read(init, 0, init.length, 0);
        if (bytesRead !== init.length) throw new Error("Не прочитан блок инициализации MP4.");
        const mime = avcMime(init);
        const probe = spawnSync(ffprobe, ["-v", "error", "-show_entries",
            "format=duration:stream=codec_type,codec_name,pix_fmt,width,height,color_transfer,avg_frame_rate:packet=codec_type,pos,pts_time,flags",
            "-of", "json", filename], { encoding: "utf8", maxBuffer: 16 * 1024 * 1024, timeout: 45_000, windowsHide: true });
        if (probe.error || probe.status !== 0) throw new Error("FFprobe не прочитал локальную фикстуру.");
        const data = JSON.parse(probe.stdout);
        const video = data.streams.find(stream => stream.codec_type === "video");
        const rate = video?.avg_frame_rate?.split("/").map(Number) ?? [];
        const fps = rate[0] / rate[1];
        const duration = Number(data.format.duration);
        if (video?.codec_name !== "h264" || video.width !== 1920 || video.height !== 1080 || video.pix_fmt !== "yuv420p" ||
            ["smpte2084", "arib-std-b67"].includes(video.color_transfer) || !(fps >= 23.975 && fps <= 24.01) ||
            !Number.isFinite(duration) || start + 1 + frames / fps >= duration) {
            throw new Error("Нужна локальная открытая SDR-фикстура AVC 1920×1080 при 24 кадрах/с, содержащая указанный интервал.");
        }
        const fragments = timeFragments(index.ranges, data.packets, duration);
        const earlier = fragments.findLastIndex(item => item.at <= start - 0.16);
        const stop = fragments.findIndex(item => item.at >= start + 1.1 + frames / fps);
        const indices = new Set([0]);
        for (let i = Math.max(0, earlier); i < (stop < 0 ? fragments.length : stop); i++) indices.add(i);
        const ranges = [index.initialization, ...Array.from(indices, i => fragments[i])];
        const clip = await Promise.all(ranges.map(async ({ from, to }) => {
            const bytes = Buffer.alloc(to - from + 1);
            if ((await file.read(bytes, 0, bytes.length, from)).bytesRead !== bytes.length) throw new Error("Оборван фрагмент MP4.");
            return bytes;
        }));
        const hash = createHash("sha256");
        for await (const bytes of createReadStream(filename)) hash.update(bytes);
        const stat = await file.stat();
        if (stat.size !== size || stat.mtimeMs !== mtimeMs) throw new Error("Фикстура изменилась во время подготовки.");
        return { clip, metadata: { mime, fps, width: video.width, height: video.height, start, frames, duration,
            sha256: hash.digest("hex"), fragments: clip.map((_, i) => `/sample/${i}`) } };
    } finally {
        await file.close();
    }
}

async function receive(request, limit) {
    if (!/^\d+$/.test(request.headers["content-length"]) || Number(request.headers["content-length"]) > limit) {
        throw new Error("Недопустимый размер локального результата.");
    }
    const chunks = [];
    let size = 0;
    for await (const chunk of request) {
        size += chunk.length;
        if (size > limit) throw new Error("Превышен предел результата.");
        chunks.push(chunk);
    }
    return Buffer.concat(chunks);
}

async function main() {
    const { values } = parseArgs({ options: { clip: { type: "string" }, models: { type: "string" }, ort: { type: "string" },
        start: { type: "string", default: "72" }, frames: { type: "string", default: "4" },
        port: { type: "string", default: "0" }, ffprobe: { type: "string", default: "ffprobe" },
        "ort-version": { type: "string", default: "1.31.1" },
        "device-mode": { type: "string", default: "runtime" },
        "span-layout": { type: "string", default: "nchw" } } });
    if (!values.clip || !values.models || !values.ort) throw new Error("Укажите --clip, --models и --ort.");
    const version = values["ort-version"];
    if (!Object.hasOwn(builds, version)) throw new Error("Версия ORT не закреплена в стенде.");
    const deviceMode = values["device-mode"];
    if (deviceMode !== "runtime" && deviceMode !== "custom") throw new Error("Укажите --device-mode runtime или custom.");
    const spanLayout = values["span-layout"];
    if (spanLayout !== "nchw" && spanLayout !== "default") throw new Error("Укажите --span-layout nchw или default.");
    const start = Number(values.start);
    const frames = Number(values.frames);
    const port = Number(values.port);
    if (!Number.isFinite(start) || start < 0 || !Number.isInteger(frames) || frames < 2 || frames > 12 ||
        !Number.isInteger(port) || port < 0 || port > 65535) throw new Error("Недопустимый диапазон параметров запуска.");
    const filename = await realpath(values.clip);
    if (process.platform === "win32" && !/^[A-Za-z]:\\/.test(filename)) throw new Error("Укажите клип на локальном диске.");
    const { clip, metadata } = await prepareClip(filename, values.ffprobe, start, frames);
    const assets = new Map();
    const add = (route, type, body) => assets.set(route, [type, body]);
    add("/", "text/html; charset=utf-8", await readFile(join(__dirname, "webgpu-cinema.html")));
    for (const file of ["webgpu-cinema.mjs", "webgpu-tensors.mjs"]) {
        add(`/${file}`, "text/javascript; charset=utf-8", await readFile(join(__dirname, file)));
    }
    add("/clip.json", "application/json", Buffer.from(JSON.stringify({ ...metadata, ortVersion: version, deviceMode, spanLayout, modelHashes:
        Object.fromEntries(Object.entries(models).map(([name, [, digest]]) => [name, digest])) })));
    for (const [name, [file, digest]] of Object.entries(models)) {
        add(`/model/${name}`, "application/octet-stream", await exactFile(join(values.models, file), digest));
    }
    for (const [file, digest] of Object.entries(builds[version])) {
        add(`/ort/${file}`, file.endsWith(".wasm") ? "application/wasm" : "text/javascript; charset=utf-8",
            await exactFile(join(values.ort, file), digest));
    }
    clip.forEach((bytes, i) => add(`/sample/${i}`, "video/mp4", bytes));
    const server = createLabServer(assets, metadata.sha256);
    server.listen(port, "127.0.0.1", () => console.log(`http://127.0.0.1:${server.address().port}/ SHA-256 ${metadata.sha256}`));
}

function createLabServer(assets, clipSha256) {
    const server = createServer(async (request, response) => {
        const authority = `127.0.0.1:${server.address().port}`;
        const route = request.url === "/?run=1" ? "/" : request.url;
        if (request.headers.host !== authority) {
            response.writeHead(400, security).end();
            return;
        }
        if (request.method === "POST" && request.headers.origin === `http://${authority}`) {
            try {
                if (request.url === "/result" && request.headers["content-type"] === "application/json") {
                    const result = await receive(request, 64 * 1024);
                    if (JSON.parse(result).clipSha256 !== clipSha256) throw new Error("Нет отпечатка проверяемой фикстуры.");
                    assets.set("/result", ["application/json", result]);
                    response.writeHead(204, security).end();
                    return;
                }
                if (request.url === "/frame.png" && request.headers["content-type"] === "image/png") {
                    const frame = await receive(request, 32 * 1024 * 1024);
                    if (!frame.subarray(0, 8).equals(Buffer.from([137, 80, 78, 71, 13, 10, 26, 10])) ||
                        frame.length < 24 || frame.readUInt32BE(16) !== 3840 || frame.readUInt32BE(20) !== 2160) {
                        throw new Error("Нет PNG 3840×2160.");
                    }
                    assets.set("/frame.png", ["image/png", frame]);
                    response.writeHead(204, security).end();
                    return;
                }
            } catch {
                response.writeHead(400, security).end();
                return;
            }
        }
        const asset = request.method === "GET" ? assets.get(route) : undefined;
        if (!asset) response.writeHead(404, security).end();
        else response.writeHead(200, { ...security, "Content-Type": asset[0], "Content-Length": asset[1].length }).end(asset[1]);
    });
    return server;
}

if (require.main === module) main().catch(error => { console.error(error.message); process.exitCode = 1; });
module.exports = { createLabServer };
