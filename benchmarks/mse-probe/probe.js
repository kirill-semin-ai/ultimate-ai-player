"use strict";

const video = document.querySelector("video");
const start = document.getElementById("start");
const stop = document.getElementById("stop");
const statusLine = document.getElementById("status");
const report = document.getElementById("report");
const pageUrl = location.href;
let session;

function isLocalProbe() {
    return window.top === window && isSecureContext && location.protocol === "http:" &&
        location.hostname === "127.0.0.1" && location.pathname === "/" && !location.search && !location.hash;
}

function mayReadFrame(run) {
    return session === run && location.href === pageUrl && document.visibilityState === "visible" &&
        !video.mediaKeys && !video.srcObject && !video.querySelector("source") &&
        video.getAttribute("src") === run.objectUrl && (!run.sourceOpened || video.currentSrc === run.objectUrl);
}

function percent95(samples) {
    if (!samples.length) return null;
    samples.sort((a, b) => a - b);
    return samples[Math.ceil(samples.length * 0.95) - 1];
}

function finish(run, outcome, message) {
    if (session !== run) return;
    session = undefined;
    const { first, last, readMs, presentationGapsMs } = run;
    const quality = first ? video.getVideoPlaybackQuality() : null;
    const presentationMs = last?.presentationTime - first?.presentationTime;
    const submittedFrames = first && last ? last.presentedFrames - first.presentedFrames + 1 : 0;
    report.textContent = JSON.stringify({
        outcome,
        expectedFps: 24000 / 1001,
        expectedFrames: 192,
        size: run.size ?? null,
        samples: readMs.length,
        submittedFrames,
        missedCallbacks: submittedFrames - readMs.length,
        observedFps: presentationMs > 0 ? (submittedFrames - 1) * 1000 / presentationMs : null,
        mediaSeconds: first && last ? last.mediaTime - first.mediaTime : null,
        browserTotalVideoFrames: quality?.totalVideoFrames ?? null,
        browserDroppedVideoFrames: quality?.droppedVideoFrames ?? null,
        presentationIntervalP95Ms: percent95(presentationGapsMs),
        videoFrameCreateCloseP95Ms: percent95(readMs)
    }, null, 2);

    run.controller.abort();
    run.sourceObserver.disconnect();
    clearTimeout(run.timeout);
    if (run.frameRequest !== undefined) video.cancelVideoFrameCallback(run.frameRequest);
    video.pause();
    video.srcObject = null;
    video.removeAttribute("src");
    video.load();
    if (run.objectUrl) URL.revokeObjectURL(run.objectUrl);
    statusLine.textContent = message;
    start.disabled = !isLocalProbe() || location.href !== pageUrl;
    stop.disabled = true;
}

function requireCurrent(run) {
    if (mayReadFrame(run)) return true;
    finish(run, "ineligible", "Измерение остановлено: вкладка, источник или режим доступа изменились.");
    return false;
}

function waitFor(target, event, signal, begin) {
    return new Promise((resolve, reject) => {
        if (signal.aborted) {
            reject(signal.reason);
            return;
        }
        const options = { once: true, signal };
        target.addEventListener(event, resolve, options);
        target.addEventListener("error", () => reject(new Error("MediaSource не принял тестовые данные.")), options);
        signal.addEventListener("abort", () => reject(signal.reason), { once: true });
        begin();
    });
}

function measureFrame(run, metadata) {
    if (!requireCurrent(run)) return;
    try {
        const before = performance.now();
        const frame = new VideoFrame(video, { timestamp: Math.round(metadata.mediaTime * 1_000_000) });
        try {
            run.size ??= [frame.displayWidth, frame.displayHeight];
        } finally {
            frame.close();
        }
        run.readMs.push(performance.now() - before);
        if (run.last) run.presentationGapsMs.push(metadata.presentationTime - run.last.presentationTime);
        run.first ??= metadata;
        run.last = metadata;
        run.frameRequest = video.requestVideoFrameCallback((_, next) => measureFrame(run, next));
    } catch (error) {
        finish(run, "error", `VideoFrame недоступен. ${error.message}`);
    }
}

async function startProbe() {
    if (session || !isLocalProbe() || location.href !== pageUrl || document.visibilityState !== "visible") return;
    if (!window.MediaSource || !window.VideoFrame || !video.requestVideoFrameCallback || !video.getVideoPlaybackQuality) {
        statusLine.textContent = "В этом браузере недоступен MediaSource, VideoFrame или счётчик вывода кадров.";
        return;
    }
    if (video.mediaKeys || video.srcObject || video.hasAttribute("src") || video.querySelector("source")) {
        statusLine.textContent = "Измерение доступно только для встроенного синтетического клипа.";
        return;
    }

    const controller = new AbortController();
    const run = { controller, objectUrl: null, readMs: [], presentationGapsMs: [] };
    const { signal } = controller;
    session = run;
    start.disabled = true;
    stop.disabled = false;
    report.textContent = "";
    statusLine.textContent = "Загружаем синтетические кадры в MediaSource…";

    run.sourceObserver = new MutationObserver(() => requireCurrent(run));
    run.sourceObserver.observe(video, { attributes: true, attributeFilter: ["src"], childList: true });
    video.addEventListener("encrypted", () => finish(run, "ineligible", "Измерение остановлено: обнаружено зашифрованное видео."), { signal });
    video.addEventListener("error", () => finish(run, "error", "Не удалось декодировать синтетический клип."), { signal });
    video.addEventListener("ended", () => {
        if (requireCurrent(run)) finish(run, run.first ? "completed" : "error",
            run.first ? "Измерение завершено." : "Браузер не вернул ни одного кадра.");
    }, { signal });
    window.addEventListener("hashchange", () => requireCurrent(run), { signal });
    window.addEventListener("popstate", () => requireCurrent(run), { signal });
    window.addEventListener("pagehide", () => finish(run, "ineligible", "Вкладка закрыта или изменена."), { signal });
    document.addEventListener("visibilitychange", () => requireCurrent(run), { signal });
    run.timeout = setTimeout(() => finish(run, "timeout", "Браузер не завершил измерение за 20 секунд."), 20_000);

    try {
        const response = await fetch("/fixture.mp4", { credentials: "omit", mode: "same-origin", redirect: "error", signal });
        if (!response.ok) throw new Error("Синтетический клип не найден.");
        const mediaType = response.headers.get("Content-Type");
        if (!mediaType || !MediaSource.isTypeSupported(mediaType)) throw new Error("Браузер не поддерживает H.264 fMP4 через MediaSource.");
        const fixture = await response.arrayBuffer();
        if (!requireCurrent(run)) return;
        const source = new MediaSource();
        run.objectUrl = URL.createObjectURL(source);
        await waitFor(source, "sourceopen", signal, () => { video.src = run.objectUrl; });
        run.sourceOpened = true;
        if (!requireCurrent(run)) return;
        const buffer = source.addSourceBuffer(mediaType);
        await waitFor(buffer, "updateend", signal, () => buffer.appendBuffer(fixture));
        if (!requireCurrent(run)) return;
        source.endOfStream();
        run.frameRequest = video.requestVideoFrameCallback((_, metadata) => measureFrame(run, metadata));
        statusLine.textContent = "Измеряем кадры…";
        await video.play();
    } catch (error) {
        if (!signal.aborted) finish(run, "error", error.message);
    }
}

start.addEventListener("click", () => void startProbe());
stop.addEventListener("click", () => { if (session) finish(session, "stopped", "Измерение остановлено."); });
if (!isLocalProbe()) {
    start.disabled = true;
    statusLine.textContent = "Откройте локальный адрес, напечатанный командой запуска.";
}
