"use strict";

const video = document.getElementById("video");
const start = document.getElementById("start");
const stop = document.getElementById("stop");
const status = document.getElementById("status");
const grant = location.hash.slice(1);
const requestedAutomation = location.search === "?run=1";
history.replaceState(null, "", "/");
let settings;
let active;

function localFetch(path, options = {}) {
    return fetch(path, { ...options, credentials: "omit", redirect: "error", cache: "no-store" });
}

function cancel(reason) {
    if (!active) return;
    active.abort(new Error(reason));
    void localFetch("/abort/" + grant, { method: "POST", keepalive: true }).catch(() => {});
    video.pause();
}

function waitFor(element, event, signal, action) {
    return new Promise((resolve, reject) => {
        if (signal.aborted) return reject(signal.reason);
        const listeners = new AbortController();
        function complete(error) {
            listeners.abort();
            signal.removeEventListener("abort", onAbort);
            if (error) reject(error);
            else resolve();
        }
        function onAbort() { complete(signal.reason); }
        element.addEventListener(event, () => complete(), { once: true, signal: listeners.signal });
        element.addEventListener("error", () => complete(new Error("MediaSource отклонил фрагмент.")),
            { once: true, signal: listeners.signal });
        signal.addEventListener("abort", onAbort, { once: true });
        try { action(); } catch (error) { complete(error); }
    });
}

async function pace(end, started, signal) {
    const timeToPublish = started + (end - 12) * 1000;
    while (performance.now() < timeToPublish) {
        signal.throwIfAborted();
        await new Promise(resolve => setTimeout(resolve, 80));
    }
}

async function upload(index, bytes, signal) {
    const deadline = performance.now() + 12_000;
    for (;;) {
        signal.throwIfAborted();
        const response = await localFetch("/publish/" + grant + "/" + index, {
            method: "POST", body: bytes, signal: AbortSignal.any([signal, AbortSignal.timeout(6000)]),
            headers: { "Content-Type": "application/octet-stream" }
        });
        if (response.status === 204) return;
        if (response.status !== 429 || performance.now() > deadline) {
            throw new Error("Нативный получатель отклонил очередной фрагмент.");
        }
        await new Promise(resolve => setTimeout(resolve, 250));
    }
}

async function begin() {
    if (!settings || active || video.mediaKeys) return;
    active = new AbortController();
    const { signal } = active;
    const runStarted = performance.now();
    const source = new MediaSource();
    const objectUrl = URL.createObjectURL(source);
    const posts = [];
    let firstFrame = null;
    let preview;
    let frameCallback;
    let removed = 0;
    start.disabled = true;
    stop.disabled = false;
    status.textContent = "Передача проверенных фрагментов 1080p…";
    function frame(now) {
        firstFrame ??= now;
        frameCallback = video.requestVideoFrameCallback(frame);
    }
    try {
        await waitFor(source, "sourceopen", AbortSignal.any([signal, AbortSignal.timeout(6000)]), () => { video.src = objectUrl; });
        const buffer = source.addSourceBuffer(settings.mime);
        frameCallback = video.requestVideoFrameCallback(frame);
        for (const [index, part] of settings.parts.entries()) {
            if (video.mediaKeys) throw new Error("Видео использует защищённый режим.");
            if (index > 1) await pace(part.end, runStarted, signal);
            const response = await localFetch("/source/" + grant + "/" + index,
                { signal: AbortSignal.any([signal, AbortSignal.timeout(8000)]) });
            if (!response.ok) throw new Error("Локальный источник отклонил запрос фрагмента.");
            const bytes = await response.arrayBuffer();
            await waitFor(buffer, "updateend", AbortSignal.any([signal, AbortSignal.timeout(6000)]), () => buffer.appendBuffer(bytes));
            if (video.mediaKeys) throw new Error("Видео использует защищённый режим.");
            const mark = performance.now();
            await upload(index, bytes, signal);
            posts.push(performance.now() - mark);
            if (index === 1) {
                await waitFor(video, "playing", AbortSignal.any([signal, AbortSignal.timeout(6000)]),
                    () => { void video.play().catch(error => cancel(error.message)); });
                const deadline = performance.now() + 4500;
                while (firstFrame === null && performance.now() < deadline) {
                    signal.throwIfAborted();
                    await new Promise(resolve => setTimeout(resolve, 80));
                }
                if (firstFrame === null) throw new Error("Браузер не показал кадр локального источника.");
                const { totalVideoFrames, droppedVideoFrames } = video.getVideoPlaybackQuality();
                preview = { browserFrames: totalVideoFrames, browserDropped: droppedVideoFrames,
                    browserMediaTime: video.currentTime, startMs: firstFrame - runStarted };
                video.pause();
                status.textContent = "Предпросмотр на паузе. Фрагменты передаются в mpv.";
            }
            const trim = part.time - 12;
            if (trim > removed + 4) {
                await waitFor(buffer, "updateend", AbortSignal.any([signal, AbortSignal.timeout(6000)]), () => buffer.remove(0, trim));
                removed = trim;
            }
        }
        const ordered = posts.toSorted((one, two) => one - two);
        const report = await localFetch("/report/" + grant, {
            method: "POST", signal, headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ ...preview,
                postMedianMs: ordered[Math.ceil(ordered.length * 0.5) - 1], postP95Ms: ordered[Math.ceil(ordered.length * 0.95) - 1] })
        });
        if (!report.ok) throw new Error("Стенд отклонил метрики страницы.");
        source.endOfStream();
        const result = await localFetch("/finish/" + grant, { method: "POST", signal });
        if (!result.ok) throw new Error("Нативный сеанс не подтвердил завершение.");
        status.textContent = "Все фрагменты переданы.";
    } catch (error) {
        cancel(error.message);
        status.textContent = "Сеанс завершён. " + error.message;
    } finally {
        active = null;
        stop.disabled = true;
        video.cancelVideoFrameCallback(frameCallback);
        video.pause();
        video.removeAttribute("src");
        video.load();
        URL.revokeObjectURL(objectUrl);
    }
}

start.addEventListener("click", () => { void begin(); });
stop.addEventListener("click", () => cancel("Передача остановлена пользователем."));
video.addEventListener("encrypted", () => cancel("Видео использует защищённый режим."));
window.addEventListener("pagehide", () => cancel("Страница закрыта."));

async function configure() {
    if (!/^[a-f0-9]{48}$/.test(grant) || !("MediaSource" in window) ||
        !("requestVideoFrameCallback" in HTMLVideoElement.prototype)) {
        throw new Error("Нет разрешения сеанса или требуемого API MediaSource.");
    }
    const result = await localFetch("/publisher.json", { headers: { "X-UAP-Publisher": grant } });
    if (!result.ok) throw new Error("Локальный сеанс недоступен.");
    settings = await result.json();
    if (!MediaSource.isTypeSupported(settings.mime)) throw new Error("Объявленный формат MediaSource недоступен.");
    start.disabled = false;
    status.textContent = "Можно начать передачу из локального MediaSource.";
    if (requestedAutomation && settings.automation) await begin();
}

configure().catch(error => { status.textContent = error.message; });
