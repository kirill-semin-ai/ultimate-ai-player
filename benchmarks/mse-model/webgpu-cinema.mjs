import * as ort from "/ort/ort.webgpu.min.mjs";
import { prepareTransforms } from "./webgpu-tensors.mjs";

const video = document.querySelector("#video");
const canvas = document.querySelector("#preview");
const status = document.querySelector("#status");
const start = document.querySelector("#start");
const stop = document.querySelector("#stop");
let selectedRun = null;

ort.env.wasm.numThreads = 1;
ort.env.wasm.wasmPaths = new URL("/ort/", location.href).href;
ort.env.logLevel = "warning";

async function resource(url, signal) {
    const response = await fetch(url, { signal, credentials: "omit" });
    if (!response.ok) throw new Error(`Ресурс стенда недоступен (HTTP ${response.status}).`);
    return response;
}

function once(target, event, signal) {
    return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => finish(new Error(`Не получено событие ${event}.`)), 15_000);
        const abort = () => finish(signal.reason ?? new Error("Измерение прервано."));
        const error = () => finish(new Error(`Ошибка MediaSource до события ${event}.`));
        const complete = () => finish();
        function finish(reason) {
            clearTimeout(timeout);
            signal.removeEventListener("abort", abort);
            target.removeEventListener("error", error);
            target.removeEventListener(event, complete);
            if (reason) reject(reason);
            else resolve();
        }
        signal.addEventListener("abort", abort, { once: true });
        target.addEventListener(event, complete, { once: true });
        target.addEventListener("error", error, { once: true });
        if (signal.aborted) abort();
    });
}

async function loadSource(metadata, signal) {
    const source = new MediaSource();
    const url = URL.createObjectURL(source);
    try {
        const opened = once(source, "sourceopen", signal);
        video.src = url;
        await opened;
        source.duration = metadata.duration;
        const buffer = source.addSourceBuffer(metadata.mime);
        for (const part of metadata.fragments) {
            const bytes = await (await resource(part, signal)).arrayBuffer();
            const ready = once(buffer, "updateend", signal);
            buffer.appendBuffer(bytes);
            await ready;
        }
        if (video.readyState < 1) await once(video, "loadedmetadata", signal);
        if (video.videoWidth !== metadata.width || video.videoHeight !== metadata.height || video.mediaKeys) {
            throw new Error("Нужен подтверждённый открытый SDR-растр 1920×1080.");
        }
        const seek = Math.max(0.002, metadata.start - 2 / metadata.fps);
        const seeked = once(video, "seeked", signal);
        video.currentTime = seek;
        await seeked;
        return url;
    } catch (error) {
        URL.revokeObjectURL(url);
        throw error;
    }
}

function collectFrames(metadata, transforms, signal, frames) {
    return new Promise((resolve, reject) => {
        let handle;
        const timeout = setTimeout(() => finish(new Error("Не получены последовательные кадры MediaSource.")), 10_000);
        const canceled = () => finish(signal.reason ?? new Error("Измерение прервано."));
        function finish(error) {
            clearTimeout(timeout);
            signal.removeEventListener("abort", canceled);
            if (handle !== undefined) video.cancelVideoFrameCallback(handle);
            video.pause();
            if (error) reject(error);
            else resolve();
        }
        function onFrame(_, frame) {
            try {
                if (frame.mediaTime >= metadata.start - 2.5 / metadata.fps &&
                    frame.mediaTime > (frames.at(-1)?.time ?? -1)) {
                    if (frame.width !== metadata.width || frame.height !== metadata.height || video.mediaKeys) {
                        throw new Error("Источник сменил размер или требует защищённое воспроизведение.");
                    }
                    frames.push({ time: frame.mediaTime, presented: frame.presentedFrames, texture: transforms.capture(video) });
                }
                if (frames.length >= metadata.frames) finish();
                else handle = video.requestVideoFrameCallback(onFrame);
            } catch (error) {
                finish(error);
            }
        }
        signal.addEventListener("abort", canceled, { once: true });
        if (signal.aborted) return canceled();
        handle = video.requestVideoFrameCallback(onFrame);
        video.play().catch(finish);
    });
}

function saveReport(report) {
    window.universalAiReport = JSON.parse(JSON.stringify(report));
    return fetch("/result", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(report) });
}

function describeTimings(values) {
    if (!values.length) return null;
    const sorted = [...values].sort((a, b) => a - b);
    const middle = (sorted.length - 1) / 2;
    const medianMs = (sorted[Math.floor(middle)] + sorted[Math.ceil(middle)]) / 2;
    const p95Ms = sorted[Math.ceil(sorted.length * 0.95) - 1];
    return { count: sorted.length, medianMs, p95Ms, maxMs: sorted.at(-1),
        totalMs: sorted.reduce((sum, value) => sum + value, 0) };
}

async function infer(model, buffer, type, dims, outputDims, device) {
    const tensor = ort.Tensor.fromGpuBuffer(buffer, { dataType: type, dims });
    try {
        const outputs = await model.run({ [model.inputNames[0]]: tensor });
        const output = outputs[model.outputNames[0]];
        if (output.location !== "gpu-buffer" || output.type !== type || String(output.dims) !== String(outputDims)) {
            output.dispose();
            throw new Error("ONNX вернул несовместимый тип, размер или расположение тензора.");
        }
        await device.queue.onSubmittedWorkDone();
        return output;
    } finally {
        tensor.dispose();
    }
}

async function analyze(signal) {
    const metadata = await (await resource("/clip.json", signal)).json();
    const ownsDevice = metadata.deviceMode === "custom";
    const report = { runtime: ort.env.versions.web, deviceMode: metadata.deviceMode, spanLayout: metadata.spanLayout,
        clipSha256: metadata.sha256, sourceFps: metadata.fps,
        hashes: metadata.modelHashes, frames: [], pairs: [], result: "running", stage: "adapter" };
    const frames = [];
    const srOutputs = [];
    const errors = [];
    let device;
    let span;
    let rife;
    let url;
    const onDeviceError = event => { if (errors.length < 6) errors.push(event.error.message.slice(0, 512)); };
    const encrypted = () => selectedRun?.abort(new Error("Обнаружено событие защищённого воспроизведения."));
    video.addEventListener("encrypted", encrypted);
    try {
        if (report.runtime !== metadata.ortVersion) throw new Error("Версия браузерной сборки не совпадает с параметрами стенда.");
        if (!navigator.gpu || !MediaSource.isTypeSupported(metadata.mime) || !video.requestVideoFrameCallback) {
            throw new Error("Нужно совместимое браузерное окружение WebGPU, MediaSource и AVC/AAC.");
        }
        if (ownsDevice) {
            const adapter = await navigator.gpu.requestAdapter({ powerPreference: "high-performance" });
            if (!adapter || adapter.info.isFallbackAdapter) throw new Error("Нет аппаратного WebGPU-адаптера.");
            device = await adapter.requestDevice({
                requiredFeatures: adapter.features.has("shader-f16") ? ["shader-f16"] : [],
                requiredLimits: { maxBufferSize: adapter.limits.maxBufferSize,
                    maxStorageBufferBindingSize: adapter.limits.maxStorageBufferBindingSize }
            });
        }
        const provider = ownsDevice ? { name: "webgpu", device } : { name: "webgpu" };
        const sessionOptions = { executionProviders: [provider], preferredOutputLocation: "gpu-buffer", enableMemPattern: false };
        const spanOptions = metadata.spanLayout === "nchw"
            ? { ...sessionOptions, executionProviders: [{ ...provider, preferredLayout: "NCHW" }] }
            : sessionOptions;
        async function openSpan() {
            report.stage = "span-session";
            status.textContent = "Подготавливается утверждённый граф SPAN.";
            await saveReport(report);
            signal.throwIfAborted();
            const mark = performance.now();
            span = await ort.InferenceSession.create(new URL("/model/span", location.href).href, spanOptions);
            report.spanInitMs = performance.now() - mark;
        }
        if (!ownsDevice) {
            // ORT 1.31.1 binds GPU tensors to device ID 0. Its own device has that ID in both sessions.
            await openSpan();
            report.stage = "runtime-device";
            device = await ort.env.webgpu.device;
        }
        if (!(device instanceof GPUDevice) || !device.adapterInfo || device.adapterInfo.isFallbackAdapter) {
            throw new Error("WebGPU не подтвердил аппаратное устройство, участвующее в выводе.");
        }
        report.adapter = { vendor: device.adapterInfo.vendor, architecture: device.adapterInfo.architecture };
        report.device = { shaderF16: device.features.has("shader-f16"), maxBufferSize: device.limits.maxBufferSize,
            maxStorageBufferBindingSize: device.limits.maxStorageBufferBindingSize };
        device.lost.then(details => {
            if (details.reason !== "destroyed" && selectedRun?.signal === signal) selectedRun.abort(new Error(details.message));
        });
        device.addEventListener("uncapturederror", onDeviceError);
        report.deviceErrors = errors;
        const transforms = await prepareTransforms(device, metadata.width, metadata.height);
        report.raster = { width: transforms.outWidth, height: transforms.outHeight, padTop: transforms.padTop,
            padLeft: transforms.padLeft, paddedWidth: transforms.padWidth, paddedHeight: transforms.padHeight };
        report.stage = "source";
        status.textContent = "Загружается локальное видео MediaSource.";
        await saveReport(report);
        url = await loadSource(metadata, signal);
        await collectFrames(metadata, transforms, signal, frames);
        await device.queue.onSubmittedWorkDone();
        report.frames = frames.map(({ time, presented }) => ({ time, presented }));
        if (ownsDevice) await openSpan();
        let mark;
        const spanTimes = [];
        const spanIngressTimes = [];
        report.stage = "span-run";
        for (const frame of frames) {
            signal.throwIfAborted();
            mark = performance.now();
            const input = transforms.spanInput(frame.texture);
            try {
                await device.queue.onSubmittedWorkDone();
                spanIngressTimes.push(performance.now() - mark);
                mark = performance.now();
                srOutputs.push(await infer(span, input, "float32", [1, 3, metadata.height, metadata.width],
                    [1, 3, transforms.outHeight, transforms.outWidth], device));
                spanTimes.push(performance.now() - mark);
            } finally {
                input.destroy();
            }
        }
        report.span = { warmupMs: spanTimes[0], measured: describeTimings(spanTimes.slice(1)), ingress: describeTimings(spanIngressTimes) };
        const anchor = frames.reduce((best, frame, index) => Math.abs(frame.time - metadata.start) < Math.abs(frames[best].time - metadata.start) ? index : best, 0);
        report.preview = { kind: "span", mediaTime: frames[anchor].time };
        report.stage = "frame-export";
        const bytes = await transforms.readRgba(srOutputs[anchor]);
        canvas.getContext("2d").putImageData(new ImageData(bytes, transforms.outWidth, transforms.outHeight), 0, 0);
        const frame = await new Promise(resolve => canvas.toBlob(resolve, "image/png"));
        if (!frame) throw new Error("Браузер не закодировал контрольный PNG.");
        const saved = await fetch("/frame.png", { method: "POST", body: frame, signal });
        if (!saved.ok) throw new Error("Локальный стенд не сохранил PNG.");
        canvas.hidden = false;
        report.stage = "rife-session";
        await saveReport(report);
        if (!report.device.shaderF16) throw new Error("Устройство не предоставляет shader-f16 для утверждённого RIFE.");
        status.textContent = "Подготавливается утверждённый граф RIFE Heavy.";
        mark = performance.now();
        rife = await ort.InferenceSession.create(new URL("/model/rife", location.href).href, sessionOptions);
        report.rifeInitMs = performance.now() - mark;
        if (!ownsDevice && await ort.env.webgpu.device !== device) {
            throw new Error("Сеансы SPAN и RIFE используют разные устройства WebGPU.");
        }
        report.stage = "rife-run";
        for (let i = 1; i < frames.length; i++) {
            signal.throwIfAborted();
            const delta = frames[i].time - frames[i - 1].time;
            if (frames[i].presented !== frames[i - 1].presented + 1 || Math.abs(delta * metadata.fps - 1) > 0.12) continue;
            mark = performance.now();
            const input = transforms.rifeInput(srOutputs[i - 1].gpuBuffer, srOutputs[i].gpuBuffer);
            try {
                await device.queue.onSubmittedWorkDone();
                const ingressMs = performance.now() - mark;
                mark = performance.now();
                const output = await infer(rife, input, "float16", [1, 11, transforms.padHeight, transforms.padWidth],
                    [1, 3, transforms.padHeight, transforms.padWidth], device);
                report.pairs.push({ a: frames[i - 1].time, b: frames[i].time,
                    midpoint: (frames[i - 1].time + frames[i].time) / 2, ingressMs, inferMs: performance.now() - mark });
                output.dispose();
            } finally {
                input.destroy();
            }
        }
        if (!report.pairs.length) throw new Error("Для RIFE не получено соседней пары без пропусков.");
        report.rife = { warmupMs: report.pairs[0].inferMs, measured: describeTimings(report.pairs.slice(1).map(pair => pair.inferMs)),
            ingress: describeTimings(report.pairs.map(pair => pair.ingressMs)) };
        if (errors.length) throw new Error("WebGPU зарегистрировал ошибку устройства.");
        report.result = "completed";
        report.stage = "finished";
        status.textContent = "Измерение завершено. Доступны JSON и контрольный PNG.";
    } catch (error) {
        report.result = "failed";
        report.error = String(error.message ?? error).slice(0, 2400);
        status.textContent = `Измерение остановлено (${report.stage}). ${report.error}`;
    } finally {
        video.removeEventListener("encrypted", encrypted);
        video.pause();
        video.removeAttribute("src");
        video.load();
        if (url) URL.revokeObjectURL(url);
        try {
            await saveReport(report);
        } finally {
            for (const frame of frames) frame.texture.destroy();
            for (const output of srOutputs) output.dispose();
            try {
                if (rife) await rife.release();
                if (span) await span.release();
            } finally {
                device?.removeEventListener("uncapturederror", onDeviceError);
                if (ownsDevice) device?.destroy();
            }
        }
    }
}

async function begin() {
    if (selectedRun) return;
    selectedRun = new AbortController();
    start.disabled = true;
    stop.disabled = false;
    status.textContent = "Инициализируется аппаратный адаптер.";
    try {
        await analyze(selectedRun.signal);
    } catch (error) {
        status.textContent = `Измерение остановлено. ${String(error.message ?? error)}`;
    } finally {
        selectedRun = null;
        stop.disabled = true;
        start.disabled = false;
    }
}

start.addEventListener("click", begin);
stop.addEventListener("click", () => selectedRun?.abort());
window.addEventListener("pagehide", () => selectedRun?.abort());
if (new URL(location.href).searchParams.get("run") === "1") void begin();
