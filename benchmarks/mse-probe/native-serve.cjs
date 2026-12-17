"use strict";

const { spawnSync } = require("node:child_process");
const { createHash } = require("node:crypto");
const { readFileSync } = require("node:fs");
const { open, realpath } = require("node:fs/promises");
const { createServer } = require("node:http");
const { join } = require("node:path");
const { Readable } = require("node:stream");
const { pipeline } = require("node:stream/promises");
const { parseArgs } = require("node:util");

const maxFragmentBytes = 24 * 1024 * 1024;
const maxFileBytes = 2 * 1024 * 1024 * 1024;
const secureHeaders = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; connect-src 'self'; media-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
    "Cross-Origin-Resource-Policy": "same-origin",
    "Referrer-Policy": "no-referrer",
    "X-Content-Type-Options": "nosniff"
};

function *boxHeaders(bytes, start = 0, end = bytes.length) {
    for (let offset = start; offset < end;) {
        if (offset + 8 > end) throw new Error("Оборван заголовок MP4.");
        const header = bytes.readUInt32BE(offset) === 1 ? 16 : 8;
        if (offset + header > end) throw new Error("Оборван расширенный заголовок MP4.");
        const size = header === 16 ? Number(bytes.readBigUInt64BE(offset + 8)) : bytes.readUInt32BE(offset);
        if (!Number.isSafeInteger(size) || size < header || offset + size > end) throw new Error("Недопустимый размер блока MP4.");
        yield { type: bytes.toString("ascii", offset + 4, offset + 8), data: offset + header, end: offset + size };
        offset += size;
    }
}

async function indexFragments(file, length) {
    const header = Buffer.alloc(16);
    const starts = [];
    let clipEnd = length;
    let expectMedia = false;
    for (let offset = 0; offset < length;) {
        const { bytesRead } = await file.read(header, 0, header.length, offset);
        if (bytesRead < 8) throw new Error("Оборван заголовок фрагмента MP4.");
        const typed = header.toString("ascii", 4, 8);
        const size32 = header.readUInt32BE(0);
        const extended = size32 === 1;
        if (extended && bytesRead < 16) throw new Error("Оборван расширенный заголовок фрагмента MP4.");
        const size = extended ? Number(header.readBigUInt64BE(8)) : size32;
        if (!Number.isSafeInteger(size) || size < (extended ? 16 : 8) || offset + size > length) {
            throw new Error("Недопустимый размер фрагмента MP4.");
        }
        if (expectMedia && typed !== "mdat") throw new Error("Ожидался блок mdat сразу после moof.");
        if (typed === "moof") starts.push(offset);
        expectMedia = typed === "moof";
        if (typed === "mfra") {
            if (offset + size !== length || !starts.length) throw new Error("Индекс mfra должен завершать медиафайл.");
            clipEnd = offset;
        }
        offset += size;
    }
    if (expectMedia || !starts.length || starts[0] > maxFragmentBytes) throw new Error("Нужен фрагментированный MP4 с блоками moof/mdat.");
    const ranges = starts.map((from, i) => ({ from, to: (starts[i + 1] ?? clipEnd) - 1 }));
    if (ranges.some(({ from, to }) => to - from + 1 > maxFragmentBytes)) {
        throw new Error("Фрагмент MP4 больше 24 МиБ. Используйте интервал ключевых кадров до двух секунд.");
    }
    return { initialization: { from: 0, to: starts[0] - 1 }, ranges };
}

function avcMime(initialization) {
    const descend = (bytes, parent, type) => [...boxHeaders(bytes, parent.data, parent.end)].filter(box => box.type === type);
    const root = { data: 0, end: initialization.length };
    const movies = descend(initialization, root, "moov");
    if (descend(initialization, root, "pssh").length || movies.some(movie => descend(initialization, movie, "pssh").length)) {
        throw new Error("В клипе указана защита контента.");
    }
    const tracks = movies.flatMap(movie => descend(initialization, movie, "trak"));
    const stsd = tracks.flatMap(track => descend(initialization, track, "mdia"))
        .flatMap(media => descend(initialization, media, "minf"))
        .flatMap(info => descend(initialization, info, "stbl"))
        .flatMap(table => descend(initialization, table, "stsd"));
    const entries = stsd.flatMap(table => [...boxHeaders(initialization, table.data + 8, table.end)]);
    if (entries.length !== 2 || !entries.some(entry => entry.type === "mp4a")) {
        throw new Error("Нужны только открытые дорожки AVC и AAC.");
    }
    const video = entries.find(entry => entry.type === "avc1");
    if (!video || video.end - video.data < 78) throw new Error("Не найдено открытое описание AVC.");
    const config = [...boxHeaders(initialization, video.data + 78, video.end)].find(box => box.type === "avcC");
    if (!config || config.end - config.data < 4 || initialization[config.data] !== 1) {
        throw new Error("Не найдена допустимая конфигурация AVC.");
    }
    const profile = initialization.subarray(config.data + 1, config.data + 4).toString("hex");
    return `video/mp4; codecs="avc1.${profile},mp4a.40.2"`;
}

function probeFile(probeExecutable, filename) {
    const probe = spawnSync(probeExecutable, ["-v", "error", "-show_entries",
        "format=duration:stream=codec_name,codec_type,codec_tag_string,profile,width,height,pix_fmt,color_transfer,avg_frame_rate:packet=codec_type,pos,pts_time,flags",
        "-of", "json", filename], { encoding: "utf8", maxBuffer: 32 * 1024 * 1024, timeout: 45_000, windowsHide: true });
    if (probe.error || probe.status !== 0) throw new Error("FFprobe не смог проверить локальный клип.");
    const { format, streams, packets } = JSON.parse(probe.stdout);
    const video = streams.find(stream => stream.codec_type === "video");
    const audio = streams.find(stream => stream.codec_type === "audio");
    const duration = Number(format.duration);
    const ratio = video?.avg_frame_rate?.split("/").map(Number) ?? [];
    const fps = ratio[0] / ratio[1];
    if (streams.length !== 2 || video?.codec_name !== "h264" || video.codec_tag_string !== "avc1" ||
        video.width !== 1920 || video.height !== 1080 || video.pix_fmt !== "yuv420p" ||
        ["smpte2084", "arib-std-b67"].includes(video.color_transfer) ||
        !(fps >= 23.975 && fps <= 60) || audio?.codec_name !== "aac" ||
        audio.codec_tag_string !== "mp4a" || audio.profile !== "LC" || !(duration >= 315 && duration <= 2400)) {
        throw new Error("Клип должен содержать 315–2400 с SDR AVC 1920×1080 и AAC LC.");
    }
    return { duration, width: video.width, height: video.height, fps, packets };
}

function timeFragments(ranges, packets, duration) {
    const syncPoints = packets.filter(packet => packet.codec_type === "video" && packet.flags?.includes("K"))
        // SourceBuffer.remove uses presentation time. With B-frames the same
        // keyframe's decode time can cut off the end of the previous fragment.
        .map(packet => ({ pos: Number(packet.pos), at: Number(packet.pts_time) }));
    if (syncPoints.length !== ranges.length) throw new Error("Каждый фрагмент должен содержать один ключевой видеокадр.");
    return ranges.map(({ from, to }, i) => {
        const { pos, at } = syncPoints[i];
        const next = syncPoints[i + 1]?.at ?? duration;
        if (!Number.isFinite(at) || !Number.isFinite(pos) || pos <= from || pos > to ||
            (i === 0 && Math.abs(at) > 0.12) || !(next > at && next - at < 12)) {
            throw new Error("Ключевой кадр не совпадает с временной сеткой фрагмента.");
        }
        return { from, to, at: Math.max(0, at) };
    });
}

async function prepareClip(id, path, probeExecutable) {
    const filename = await realpath(path);
    if (process.platform === "win32" && !/^[A-Za-z]:\\/.test(filename)) throw new Error("Укажите файл на локальном диске.");
    const file = await open(filename, "r");
    try {
        const { size, mtimeMs } = await file.stat();
        if (!size || size > maxFileBytes) throw new Error("Размер локального файла вне диапазона 1 байт – 2 ГиБ.");
        const { initialization, ranges } = await indexFragments(file, size);
        const data = Buffer.alloc(initialization.to + 1);
        if ((await file.read(data, 0, data.length, 0)).bytesRead !== data.length) throw new Error("Не получен блок инициализации.");
        const mime = avcMime(data);
        const { duration, width, height, fps, packets } = probeFile(probeExecutable, filename);
        const fragments = timeFragments(ranges, packets, duration);
        const hash = createHash("sha256");
        for await (const chunk of fileChunks(file, 0, size - 1)) hash.update(chunk);
        const after = await file.stat();
        if (after.size !== size || after.mtimeMs !== mtimeMs) throw new Error("Локальный файл изменился во время подготовки.");
        return { file, size, mtimeMs, metadata: { id, mime, duration, width, height, fps, initialization, fragments,
            url: `/${id}.mp4`, sha256: hash.digest("hex") } };
    } catch (error) {
        await file.close();
        throw error;
    }
}

function byteRange(header, size) {
    if (header === undefined) return { from: 0, to: size - 1, partial: false };
    const match = /^bytes=(\d*)-(\d*)$/.exec(header);
    if (!match || (!match[1] && !match[2])) return null;
    const [fromText, toText] = match.slice(1);
    if (!Number.isSafeInteger(Number(fromText)) || !Number.isSafeInteger(Number(toText))) return null;
    const from = fromText ? Number(fromText) : Math.max(0, size - Number(toText));
    const to = fromText && toText ? Math.min(size - 1, Number(toText)) : size - 1;
    if (!Number.isSafeInteger(from) || !Number.isSafeInteger(to) || from < 0 || from > to) return null;
    return { from, to, partial: true };
}

async function *fileChunks(file, from, to) {
    for (let offset = from; offset <= to;) {
        const chunk = Buffer.allocUnsafe(Math.min(64 * 1024, to - offset + 1));
        const { bytesRead } = await file.read(chunk, 0, chunk.length, offset);
        if (!bytesRead) throw new Error("Локальный файл изменился во время передачи.");
        yield chunk.subarray(0, bytesRead);
        offset += bytesRead;
    }
}

async function acceptResult(request, response, authority, results, clipIds) {
    if (request.headers.origin !== `http://${authority}` || request.headers["content-type"] !== "application/json" ||
        !/^\d+$/.test(request.headers["content-length"]) || Number(request.headers["content-length"]) > 64 * 1024) {
        response.writeHead(400, secureHeaders).end();
        return;
    }
    let body = "";
    request.setEncoding("utf8");
    for await (const chunk of request) body += chunk;
    let result;
    try { result = JSON.parse(body); } catch { /* Invalid submissions are rejected below. */ }
    if (result?.version !== 1 || !clipIds.has(result?.clip?.id) || !Number.isFinite(result?.capturedWallSeconds)) {
        response.writeHead(400, secureHeaders).end();
        return;
    }
    results.push(result);
    if (results.length > 12) results.shift();
    response.writeHead(204, secureHeaders).end();
}

function createFixtureServer(clips) {
    const assets = new Map([
        ["/", ["text/html; charset=utf-8", readFileSync(join(__dirname, "native-probe.html"))]],
        ["/native-probe.js", ["text/javascript; charset=utf-8", readFileSync(join(__dirname, "native-probe.js"))]],
        ["/native-fixtures.json", ["application/json", Buffer.from(JSON.stringify(clips.map(clip => clip.metadata)))]]
    ]);
    const media = new Map(clips.map(clip => [clip.metadata.url, clip]));
    const clipIds = new Set(clips.map(clip => clip.metadata.id));
    const results = [];
    const server = createServer(async (request, response) => {
        try {
            const authority = `127.0.0.1:${server.address().port}`;
            if (request.headers.host !== authority || request.headers["sec-fetch-site"] === "cross-site") {
                response.writeHead(404, secureHeaders).end();
                return;
            }
            if (request.method === "POST" && request.url === "/native-results.json") {
                await acceptResult(request, response, authority, results, clipIds);
                return;
            }
            if (!["GET", "HEAD"].includes(request.method)) { response.writeHead(404, secureHeaders).end(); return; }
            if (request.url === "/native-results.json") {
                const body = JSON.stringify(results);
                response.writeHead(200, { ...secureHeaders, "Content-Type": "application/json", "Content-Length": Buffer.byteLength(body) });
                response.end(request.method === "HEAD" ? undefined : body);
                return;
            }
            const asset = assets.get(request.url);
            if (asset) {
                const [type, body] = asset;
                response.writeHead(200, { ...secureHeaders, "Content-Type": type, "Content-Length": body.length });
                response.end(request.method === "HEAD" ? undefined : body);
                return;
            }
            const clip = media.get(request.url);
            if (!clip) { response.writeHead(404, secureHeaders).end(); return; }
            const current = await clip.file.stat();
            if (current.size !== clip.size || current.mtimeMs !== clip.mtimeMs) {
                response.writeHead(409, secureHeaders).end();
                return;
            }
            const range = byteRange(request.headers.range, clip.size);
            if (!range) {
                response.writeHead(416, { ...secureHeaders, "Content-Range": `bytes */${clip.size}` }).end();
                return;
            }
            const { from, to, partial } = range;
            const headers = { ...secureHeaders, "Content-Type": "video/mp4", "Accept-Ranges": "bytes",
                "Content-Length": to - from + 1 };
            if (partial) headers["Content-Range"] = `bytes ${from}-${to}/${clip.size}`;
            response.writeHead(partial ? 206 : 200, headers);
            if (request.method === "HEAD") { response.end(); return; }
            const stream = Readable.from(fileChunks(clip.file, from, to), { objectMode: false });
            await pipeline(stream, response);
        } catch {
            if (!response.headersSent && !response.destroyed) response.writeHead(500, secureHeaders).end();
            else response.destroy();
        }
    });
    return server;
}

async function main() {
    const { values } = parseArgs({ options: { animation: { type: "string" }, cinema: { type: "string" },
        ffprobe: { type: "string", default: "ffprobe" } } });
    if (!values.animation || !values.cinema) throw new Error("Укажите --animation и --cinema с локальными подготовленными файлами.");
    const clips = [];
    try {
        for (const id of ["animation", "cinema"]) clips.push(await prepareClip(id, values[id], values.ffprobe));
        if (clips[0].metadata.sha256 === clips[1].metadata.sha256) throw new Error("Выберите разные клипы для двух прогонов.");
        const server = createFixtureServer(clips);
        server.on("error", error => { console.error(error.message); process.exitCode = 1; });
        server.on("close", () => Promise.all(clips.map(clip => clip.file.close())));
        server.listen(0, "127.0.0.1", () => console.log(`http://127.0.0.1:${server.address().port}/`));
    } catch (error) {
        await Promise.all(clips.map(clip => clip.file.close()));
        throw error;
    }
}

if (require.main === module) main().catch(error => { console.error(error.message); process.exitCode = 1; });
module.exports = { avcMime, byteRange, createFixtureServer, fileChunks, indexFragments, prepareClip, timeFragments };
