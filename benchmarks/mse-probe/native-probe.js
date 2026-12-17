"use strict";

const element = id => document.getElementById(id);
const video = element("video");
const clipChoice = element("clip");
const play = element("play");
const pause = element("pause");
const stop = element("stop");
const seek = element("seek");
const position = element("position");
const save = element("save");
const textStatus = element("status");
const textResults = element("results");
const nativeSource = element("native-source");
const clips = new Map();
let active;

function boundedPush(list, value, limit) {
    if (list.length === limit) list.shift();
    list.push(value);
}

function distribution(values) {
    const ordered = [...values].sort((a, b) => a - b);
    const at = fraction => ordered[Math.ceil(ordered.length * fraction) - 1] ?? null;
    return { count: ordered.length, p50: at(.5), p95: at(.95), maximum: at(1) };
}

function rangesOf(ranges) {
    return Array.from({ length: ranges.length }, (_, i) => ({ start: ranges.start(i), end: ranges.end(i) }));
}

function closeWindow(run) {
    if (run.window?.last) boundedPush(run.windows, run.window, 100);
    run.window = null;
}

function note(run, name) {
    boundedPush(run.events, { event: name, utc: new Date().toISOString(), mediaSeconds: video.currentTime }, 100);
}

function captureFrames(run) {
    run.frameId = video.requestVideoFrameCallback((now, frame) => {
        if (active !== run) return;
        run.callbackCount++;
        if (!video.paused && !video.seeking) {
            const counters = video.getVideoPlaybackQuality();
            const sample = { now, mediaSeconds: frame.mediaTime, presented: frame.presentedFrames,
                decoded: counters.totalVideoFrames, dropped: counters.droppedVideoFrames };
            if (run.window?.last && now - run.window.last.now > 800) {
                note(run, "frame-gap");
                closeWindow(run);
            }
            run.window ??= { first: sample, last: null };
            run.window.last = sample;
            boundedPush(run.displayLead, frame.expectedDisplayTime - now, 24_000);
        }
        captureFrames(run);
    });
}

function report(run, outcome) {
    const quality = video.getVideoPlaybackQuality();
    const windows = [...run.windows, ...(run.window?.last ? [run.window] : [])].map(({ first, last }) => {
        const wall = (last.now - first.now) / 1000;
        const frames = last.presented - first.presented;
        const delta = name => Number.isFinite(first[name]) && last[name] >= first[name] ? last[name] - first[name] : null;
        return { wallSeconds: wall, mediaStart: first.mediaSeconds, mediaEnd: last.mediaSeconds,
            mediaSeconds: last.mediaSeconds - first.mediaSeconds, presentedFrames: frames,
            totalFrames: delta("decoded"), droppedFrames: delta("dropped"), presentationFps: wall > 0 ? frames / wall : null };
    });
    const longest = windows.reduce((best, item) => best === null || item.wallSeconds > best.wallSeconds ? item : best, null);
    const capturedWallSeconds = (performance.now() - run.started) / 1000;
    return { version: 1, outcome, runStartedUtc: run.startedUtc, capturedUtc: new Date().toISOString(),
        capturedWallSeconds, clip: { id: run.clip.id, duration: run.clip.duration, sha256: run.clip.sha256,
            expectedWidth: run.clip.width, expectedHeight: run.clip.height, expectedFps: run.clip.fps },
        browser: navigator.userAgent, decodedWidth: video.videoWidth, decodedHeight: video.videoHeight,
        position: video.currentTime, paused: video.paused, ended: video.ended, buffering: video.readyState < 3,
        buffered: rangesOf(video.buffered),
        sourceFrameCallbacks: run.callbackCount, totalFrames: quality.totalVideoFrames,
        droppedFrames: quality.droppedVideoFrames, corruptedFrames: quality.corruptedVideoFrames,
        longestContinuousWindow: longest, windows, displayCallbackLeadMs: distribution(run.displayLead),
        appendMs: distribution(run.appendTimes), bytesAppended: run.bytesAppended, events: run.events };
}

function publish(run, outcome) {
    const result = report(run, outcome);
    textResults.textContent = JSON.stringify(result, null, 2);
    fetch("/native-results.json", { method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(result), keepalive: true }).then(response => {
        if (!response.ok) textStatus.textContent += " JSON доступен на странице.";
    }).catch(() => { textStatus.textContent += " JSON доступен на странице."; });
}

function enabled(isActive) {
    pause.disabled = stop.disabled = seek.disabled = save.disabled = !isActive;
}

function finish(run, outcome, status) {
    if (active !== run) return;
    closeWindow(run);
    note(run, outcome);
    publish(run, outcome);
    active = null;
    run.abort.abort();
    video.cancelVideoFrameCallback(run.frameId);
    video.pause();
    video.removeAttribute("src");
    video.removeAttribute("data-uap-public-source");
    video.load();
    URL.revokeObjectURL(run.objectUrl);
    nativeSource.hidden = true;
    nativeSource.removeAttribute("href");
    textStatus.textContent = status;
    enabled(false);
}

function eventOnce(target, event, signal, action) {
    return new Promise((resolve, reject) => {
        if (signal.aborted) { reject(signal.reason); return; }
        const handlers = new AbortController();
        function done(error) {
            signal.removeEventListener("abort", abort);
            handlers.abort();
            if (error) reject(error);
            else resolve();
        }
        function abort() { done(signal.reason); }
        signal.addEventListener("abort", abort, { once: true });
        target.addEventListener(event, () => done(), { once: true, signal: handlers.signal });
        target.addEventListener("error", () => done(new Error("MediaSource не принял фрагмент.")),
            { once: true, signal: handlers.signal });
        try { action?.(); } catch (error) { done(error); }
    });
}

function fragmentAt(fragments, positionSeconds) {
    const later = fragments.findIndex(fragment => fragment.at > positionSeconds);
    return later < 0 ? fragments.length - 1 : Math.max(0, later - 1);
}

async function append(run, buffer, range) {
    const signal = run.abort.signal;
    const response = await fetch(run.clip.url, { headers: { Range: `bytes=${range.from}-${range.to}` }, signal });
    if (response.status !== 206) throw new Error("Сервер не вернул запрошенный диапазон MP4.");
    const data = await response.arrayBuffer();
    if (data.byteLength !== range.to - range.from + 1) throw new Error("Фрагмент MP4 получен не полностью.");
    const start = performance.now();
    await eventOnce(buffer, "updateend", signal, () => buffer.appendBuffer(data));
    boundedPush(run.appendTimes, performance.now() - start, 2400);
    run.bytesAppended += data.byteLength;
}

async function fill(run, buffer) {
    const fragments = run.clip.fragments;
    const signal = run.abort.signal;
    let priorSeek = 0;
    let priorTrim = 0;
    let next = 0;
    let recoveredAt = null;
    while (!signal.aborted) {
        const revision = run.seekRevision;
        const at = video.currentTime;
        const first = Math.max(0, fragmentAt(fragments, at) - 1);
        const last = Math.min(fragments.length - 1, fragmentAt(fragments, at + 22) + 1);
        const trim = fragmentAt(fragments, Math.max(0, at - 16));
        const sought = priorSeek !== revision;
        const buffered = rangesOf(buffer.buffered);
        const needed = Math.min(run.clip.duration, at + 0.18);
        const covered = buffered.some(range => range.start <= at && range.end >= needed);
        const now = performance.now();
        const waiting = run.waiting;
        if (waiting && Math.abs(at - waiting.position) >= 0.05) {
            waiting.position = at;
            waiting.since = now;
        }
        // Chromium can retain nominal coverage even when the decoder's clock has
        // stopped. Give that path more time than an observed hole in the buffer.
        const waitLimit = covered ? 3500 : 500;
        const needsRepair = !sought && !video.paused && at + 0.3 < run.clip.duration && next > first + 1 &&
            waiting && now - waiting.since >= waitLimit;
        if (sought) recoveredAt = null;
        if ((sought && !covered) || needsRepair) {
            if (needsRepair) {
                if (recoveredAt !== null && Math.abs(at - recoveredAt) < 2) {
                    throw new Error("MediaSource не восстановил данные у текущей позиции.");
                }
                recoveredAt = at;
                run.waiting = { since: now, position: at };
                note(run, "buffer-recovery");
            }
            if (buffered.length) {
                await eventOnce(buffer, "updateend", signal, () => buffer.remove(0, run.source.duration));
            }
            next = first;
            priorTrim = trim;
        } else if (trim > priorTrim + 3) {
            // Trimming only history keeps the forward coded frame group intact.
            await eventOnce(buffer, "updateend", signal, () => buffer.remove(0, fragments[trim].at));
            priorTrim = trim;
        }
        priorSeek = revision;
        while (next <= last && revision === run.seekRevision) await append(run, buffer, fragments[next++]);
        if (next === fragments.length && revision === run.seekRevision && run.source.readyState === "open") run.source.endOfStream();
        // Stop and source changes can cancel a network read immediately. A timer
        // that has already fired cannot schedule new work after that cancellation.
        await new Promise(resolve => setTimeout(resolve, 125));
    }
}

async function start() {
    if (active) finish(active, "source-changed", "Предыдущий клип завершён.");
    const clip = clips.get(clipChoice.value);
    if (!clip || !MediaSource.isTypeSupported(clip.mime) || !video.requestVideoFrameCallback) {
        textStatus.textContent = "Браузер не поддерживает кодеки или измерение кадров.";
        return;
    }
    const source = new MediaSource();
    const abort = new AbortController();
    const run = { clip, abort, source, started: performance.now(), startedUtc: new Date().toISOString(),
        callbackCount: 0, seekRevision: 0, waiting: null, bytesAppended: 0, displayLead: [], appendTimes: [], events: [], windows: [],
        objectUrl: URL.createObjectURL(source) };
    active = run;
    const signal = abort.signal;
    for (const name of ["play", "playing", "pause", "waiting", "seeking", "seeked"]) {
        video.addEventListener(name, () => {
            if (name === "seeking") run.seekRevision++;
            if (name === "waiting") {
                run.waiting ??= { since: performance.now(), position: video.currentTime };
                textStatus.textContent = "Ожидаем данные MediaSource.";
            }
            if (["pause", "waiting", "seeking"].includes(name)) closeWindow(run);
            note(run, name);
            if (name === "playing") {
                run.waiting = null;
                textStatus.textContent = "Воспроизводится MediaSource.";
            }
        }, { signal });
    }
    video.addEventListener("encrypted", () => finish(run, "protected", "Обнаружена защита. Просмотр остановлен."), { signal });
    video.addEventListener("error", () => finish(run, "error", "Браузер сообщил об ошибке видео."), { signal });
    video.addEventListener("ended", () => finish(run, "ended", "Клип завершился."), { signal });
    enabled(true);
    position.value = "0";
    position.max = String(clip.duration);
    const publishedUrl = new URL(clip.url, location.href).href;
    nativeSource.href = publishedUrl;
    nativeSource.hidden = false;
    video.dataset.uapPublicSource = publishedUrl;
    textStatus.textContent = "Подготавливаем MediaSource.";
    try {
        await eventOnce(source, "sourceopen", signal, () => { video.src = run.objectUrl; });
        const buffer = source.addSourceBuffer(clip.mime);
        source.duration = clip.duration;
        await append(run, buffer, clip.initialization);
        captureFrames(run);
        video.play().catch(() => {
            if (active === run) textStatus.textContent = "Нажмите «Воспроизвести» или воспользуйтесь кнопкой на видео.";
        });
        await fill(run, buffer);
    } catch (error) {
        if (active === run) finish(run, "error", error.message);
    }
}

play.addEventListener("click", () => {
    if (!active) void start();
    else video.play().catch(error => { textStatus.textContent = error.message; });
});
pause.addEventListener("click", () => video.pause());
seek.addEventListener("click", () => {
    if (!active || !Number.isFinite(position.valueAsNumber)) return;
    video.currentTime = Math.max(0, Math.min(active.clip.duration, position.valueAsNumber));
});
stop.addEventListener("click", () => { if (active) finish(active, "stopped", "Просмотр завершён."); });
save.addEventListener("click", () => { if (active) publish(active, "checkpoint"); });
clipChoice.addEventListener("change", () => { if (active) void start(); });
window.addEventListener("pagehide", () => { if (active) finish(active, "page-closed", "Вкладка закрыта."); });

fetch("/native-fixtures.json").then(response => {
    if (!response.ok) throw new Error("Не удалось получить сведения о клипах.");
    return response.json();
}).then(data => {
    for (const clip of data) clips.set(clip.id, clip);
    clipChoice.disabled = play.disabled = false;
    textStatus.textContent = "Выберите клип и запустите просмотр.";
}).catch(error => { textStatus.textContent = error.message; });
