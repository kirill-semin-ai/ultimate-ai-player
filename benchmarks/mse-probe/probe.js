import { createGpuProbe } from "./gpu.js";

let video = document.querySelector("video");
const canvas = document.querySelector("canvas");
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

function stats(values) {
    const samples = values.filter(Number.isFinite).sort((a, b) => a - b);
    if (!samples.length) return null;
    const at = p => samples[Math.ceil(samples.length * p) - 1];
    return { samples: samples.length, p50: at(0.5), p95: at(0.95), max: at(1) };
}

function cadence(count, first, last) {
    return count >= 2 && last > first ? 1000 * (count - 1) / (last - first) : null;
}

const utc = mark => Number.isFinite(mark) ? new Date(performance.timeOrigin + mark).toISOString() : null;

function audioPairs(run) {
    const pairs = [];
    for (const [frame, videoTiming] of run.videoMarkers) {
        const match = run.audioMarkers.find(time => Math.abs(videoTiming.source - time) < 400);
        if (match !== undefined) {
            const fixtureMs = 1000 * (frame / run.fixture.fps - run.fixture.encodedAudioOnsets[run.fixture.markers.indexOf(frame)]);
            const sourceMs = videoTiming.source - match;
            const processedReadyMs = videoTiming.ready - match;
            pairs.push({ frame, fixtureMs, sourceMs, processedReadyMs, processedResidualMs: processedReadyMs - fixtureMs });
        }
    }
    return pairs;
}

function finish(run, outcome, message) {
    if (session !== run) return;
    session = undefined;
    const regular = run.result.filter(sample => !sample.quality);
    const playback = run.first ? video.getVideoPlaybackQuality() : null;
    const submitted = run.first ? run.last.presentedFrames - run.first.presentedFrames + 1 : 0;
    const pairs = audioPairs(run);
    report.textContent = JSON.stringify({
        outcome,
        model: run.fixture?.model.name ?? null,
        measuredUtc: { sourceStart: utc(run.first?.presentationTime), gpuLastCompletion: utc(run.result.at(-1)?.ready) },
        fixture: run.fixture ? { width: run.fixture.width, height: run.fixture.height, fps: run.fixture.fps,
            expectedFrames: run.fixture.frameCount } : null,
        cadence: {
            sourcePresentedFrames: submitted,
            sourceCallbacks: run.callbacks,
            sourceMissedCallbacks: submitted - run.callbacks,
            sourcePresentationFps: cadence(submitted, run.first?.presentationTime, run.last?.presentationTime),
            browserTotalVideoFrames: playback?.totalVideoFrames ?? null,
            browserDroppedVideoFrames: playback?.droppedVideoFrames ?? null,
            inferenceCompleted: run.result.length,
            inferenceSkippedBusy: run.busyFrames,
            inferenceCompletedFps: cadence(run.result.length, run.result.at(0)?.ready, run.result.at(-1)?.ready)
        },
        latencyMs: { withoutQualityReadback: {
            frameAndSubmitCpu: stats(regular.map(sample => sample.hostMs)),
            webGpuCommandsCpu: stats(regular.map(sample => sample.cpuMs)),
            callbackToGpuCompletion: stats(regular.map(sample => sample.callbackToReadyMs)),
            computeGpuTimestamp: stats(regular.map(sample => sample.computeGpuMs))
        } },
        quality: run.result.flatMap(sample => sample.quality ? [{ frame: sample.frame, ...sample.quality }] : []),
        memory: { trackedWebGpuAllocationBytes: run.gpu?.allocatedBytes ?? null,
            actualVramBytes: null, adapter: run.gpu?.adapterInfo ?? null },
        audio: { reason: run.audioReason ?? null, detectedMarkers: run.audioMarkers.length, pairs,
            sourceAbsMs: stats(pairs.map(pair => Math.abs(pair.sourceMs))),
            processedReadyAbsMs: stats(pairs.map(pair => Math.abs(pair.processedReadyMs))),
            processedResidualAbsMs: stats(pairs.map(pair => Math.abs(pair.processedResidualMs))) }
    }, null, 2);
    run.controller.abort();
    run.sourceObserver.disconnect();
    clearTimeout(run.timeout);
    if (run.frameRequest !== undefined) video.cancelVideoFrameCallback(run.frameRequest);
    video.pause();
    video.removeAttribute("src");
    video.load();
    if (run.objectUrl) URL.revokeObjectURL(run.objectUrl);
    run.gpu?.dispose();
    if (run.audio) void run.audio.close().catch(() => undefined);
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
        signal.throwIfAborted();
        const cleanup = () => {
            target.removeEventListener(event, complete);
            target.removeEventListener("error", failure);
            signal.removeEventListener("abort", cancel);
        };
        const complete = () => { cleanup(); resolve(); };
        const failure = () => { cleanup(); reject(new Error("MediaSource не принял тестовые данные.")); };
        const cancel = () => { cleanup(); reject(signal.reason); };
        target.addEventListener(event, complete, { once: true });
        target.addEventListener("error", failure, { once: true });
        signal.addEventListener("abort", cancel, { once: true });
        try { begin(); } catch (error) { cleanup(); reject(error); }
    });
}

async function prepareAudio(run) {
    let source;
    try {
        run.audio = new AudioContext();
        await run.audio.resume();
        if (!requireCurrent(run)) return;
        source = run.audio.createMediaElementSource(video);
        await run.audio.audioWorklet.addModule("/audio-marker.js");
        if (!requireCurrent(run)) return;
        const detector = new AudioWorkletNode(run.audio, "audio-marker", { outputChannelCount: [1] });
        detector.port.onmessage = event => {
            if (session !== run) return;
            const stamp = run.audio.getOutputTimestamp?.();
            if (Number.isFinite(stamp?.contextTime) && stamp.performanceTime > 0) {
                run.audioMarkers.push(stamp.performanceTime + 1000 * (event.data - stamp.contextTime));
            } else {
                run.audioReason = "Браузер не предоставил метки аудиовыхода.";
            }
        };
        source.connect(detector).connect(run.audio.destination);
        run.controller.signal.addEventListener("abort", () => { detector.port.onmessage = null; }, { once: true });
    } catch (error) {
        run.audioReason = "Измерение аудиомаркеров недоступно: " + error.message;
        if (source && session === run) source.connect(run.audio.destination);
    }
}

function handleFrame(run, now, metadata) {
    if (!requireCurrent(run)) return;
    run.frameRequest = video.requestVideoFrameCallback((time, next) => handleFrame(run, time, next));
    run.callbacks++;
    run.first ??= metadata;
    run.last = metadata;
    if (run.inFlight) { run.busyFrames++; return; }

    const index = Math.round(metadata.mediaTime * run.fixture.fps);
    const marker = run.fixture.markers.includes(index);
    const target = run.references.get(index);
    const sampleGpu = run.callbacks % 4 === 1;
    const startCpu = performance.now();
    try {
        const frame = new VideoFrame(video, { timestamp: Math.round(metadata.mediaTime * 1_000_000) });
        let result;
        try {
            if (frame.displayWidth !== run.fixture.width || frame.displayHeight !== run.fixture.height)
                throw new Error("Размер декодированного кадра отличается от контрольного.");
            result = run.gpu.render(frame, target, sampleGpu);
        } finally { frame.close(); }
        const hostMs = performance.now() - startCpu;
        run.inFlight = result.then(value => {
            if (!requireCurrent(run)) return;
            run.result.push({ frame: index, ...value, hostMs, callbackToReadyMs: value.ready - now });
            if (marker) run.videoMarkers.set(index, { source: metadata.expectedDisplayTime, ready: value.ready });
        }).catch(error => finish(run, "error", "Не удалось обработать кадр: " + error.message))
            .finally(() => { run.inFlight = null; });
    } catch (error) {
        finish(run, "error", "Недоступен вход VideoFrame: " + error.message);
    }
}

async function localResource(path, signal) {
    const response = await fetch(path, { credentials: "omit", mode: "same-origin", redirect: "error", signal });
    if (!response.ok) throw new Error("Контрольный ресурс недоступен.");
    return response;
}

async function startProbe() {
    if (session || !isLocalProbe() || location.href !== pageUrl || document.visibilityState !== "visible") return;
    if (!window.MediaSource || !window.VideoFrame || !video.requestVideoFrameCallback || !video.getVideoPlaybackQuality) {
        statusLine.textContent = "В браузере недоступен MediaSource, VideoFrame или счётчик вывода кадров.";
        return;
    }
    if (video.mediaKeys || video.srcObject || video.hasAttribute("src") || video.querySelector("source")) {
        statusLine.textContent = "Измерение доступно только для встроенного синтетического клипа.";
        return;
    }

    // An audio context can bind each HTMLMediaElement only once.
    const element = video.cloneNode(false);
    video.replaceWith(element);
    video = element;
    const controller = new AbortController();
    const run = { controller, objectUrl: null, result: [], callbacks: 0, busyFrames: 0, audioMarkers: [],
        videoMarkers: new Map(), references: new Map() };
    const { signal } = controller;
    session = run;
    start.disabled = true;
    stop.disabled = false;
    report.textContent = "";
    statusLine.textContent = "Подготовка синтетического клипа и WebGPU…";

    run.sourceObserver = new MutationObserver(() => requireCurrent(run));
    run.sourceObserver.observe(video, { attributes: true, attributeFilter: ["src"], childList: true });
    video.addEventListener("encrypted", () => finish(run, "ineligible", "Обнаружено зашифрованное видео."), { signal });
    video.addEventListener("error", () => finish(run, "error", "Не удалось декодировать синтетический клип."), { signal });
    video.addEventListener("ended", async () => {
        await run.inFlight;
        if (requireCurrent(run)) finish(run, run.result.length ? "completed" : "error",
            run.result.length ? "Измерение завершено." : "Обработанных кадров нет.");
    }, { signal });
    window.addEventListener("hashchange", () => requireCurrent(run), { signal });
    window.addEventListener("popstate", () => requireCurrent(run), { signal });
    window.addEventListener("pagehide", () => finish(run, "ineligible", "Вкладка закрыта или изменена."), { signal });
    document.addEventListener("visibilitychange", () => requireCurrent(run), { signal });
    run.timeout = setTimeout(() => finish(run, "timeout", "Время измерения истекло."), 50_000);

    const audio = prepareAudio(run);
    try {
        const [manifest, original, response] = await Promise.all([
            localResource("/fixture.json", signal).then(file => file.json()),
            localResource("/references.bin", signal).then(file => file.arrayBuffer()),
            localResource("/fixture.mp4", signal)
        ]);
        if (!requireCurrent(run)) return;
        run.fixture = manifest;
        const pixels = manifest.width * manifest.height;
        if (original.byteLength !== pixels * manifest.references.length) throw new Error("Размер эталонов отличается от манифеста.");
        manifest.references.forEach((frame, i) => run.references.set(frame, new Uint8Array(original, pixels * i, pixels)));
        const mediaType = response.headers.get("Content-Type");
        if (!mediaType || !MediaSource.isTypeSupported(mediaType)) throw new Error("Браузер не поддерживает H.264/AAC fMP4 через MediaSource.");
        const fixture = await response.arrayBuffer();
        await audio;
        if (!requireCurrent(run)) return;
        const gpu = await createGpuProbe(canvas, manifest, message => finish(run, "error", message));
        if (!requireCurrent(run)) { gpu.dispose(); return; }
        run.gpu = gpu;
        const source = new MediaSource();
        run.objectUrl = URL.createObjectURL(source);
        await waitFor(source, "sourceopen", signal, () => { video.src = run.objectUrl; });
        run.sourceOpened = true;
        if (!requireCurrent(run)) return;
        const buffer = source.addSourceBuffer(mediaType);
        await waitFor(buffer, "updateend", signal, () => buffer.appendBuffer(fixture));
        if (!requireCurrent(run)) return;
        source.endOfStream();
        run.frameRequest = video.requestVideoFrameCallback((time, metadata) => handleFrame(run, time, metadata));
        statusLine.textContent = "Обрабатываем кадры на WebGPU…";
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
