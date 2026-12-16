const displayShader = `
@group(0) @binding(0) var picture: texture_2d<f32>;
@vertex fn vertex(@builtin(vertex_index) n: u32) -> @builtin(position) vec4f {
    let points = array(vec2f(-1, -1), vec2f(3, -1), vec2f(-1, 3));
    return vec4f(points[n], 0, 1);
}
@fragment fn fragment(@builtin(position) p: vec4f) -> @location(0) vec4f {
    return textureLoad(picture, vec2i(p.xy), 0);
}`;

function inferenceShader(neighbours) {
    const offsets = neighbours.map(([x, y]) => `vec2i(${x}, ${y})`).join(", ");
    return `
@group(0) @binding(0) var decoded: texture_2d<f32>;
@group(0) @binding(1) var restored: texture_storage_2d<rgba8unorm, write>;
@group(0) @binding(2) var<storage, read> weights: array<f32>;
const offsets = array(${offsets});

fn luma(pixel: vec3f) -> f32 { return dot(pixel, vec3f(0.2126, 0.7152, 0.0722)); }

@compute @workgroup_size(8, 8) fn infer(@builtin(global_invocation_id) index: vec3u) {
    let size = textureDimensions(decoded);
    if (any(index.xy >= size)) { return; }
    let p = vec2i(index.xy);
    let edge = vec2i(size) - vec2i(1);
    let input = textureLoad(decoded, p, 0).rgb;
    let center = luma(input);
    var residual = weights[0];
    for (var c = 0u; c < 8u; c += 1u) {
        let q = clamp(p + offsets[c], vec2i(0), edge);
        let delta = center - luma(textureLoad(decoded, q, 0).rgb);
        residual += max(delta, 0) * weights[1u + 2u*c] + max(-delta, 0) * weights[2u + 2u*c];
    }
    textureStore(restored, p, vec4f(clamp(input + vec3f(residual), vec3f(0), vec3f(1)), 1));
}`;
}

const psnr = squaredError => squaredError === 0 ? null : 10 * Math.log10(255 ** 2 / squaredError);

function evaluateQuality(input, output, reference) {
    let inputSse = 0;
    let outputSse = 0;
    for (let i = 0; i < reference.length; i++) {
        const toY = bytes => 0.2126 * bytes[i*4] + 0.7152 * bytes[i*4+1] + 0.0722 * bytes[i*4+2];
        inputSse += (toY(input) - reference[i]) ** 2;
        outputSse += (toY(output) - reference[i]) ** 2;
    }
    const inputMse = inputSse / reference.length;
    const outputMse = outputSse / reference.length;
    return { inputMse, outputMse, inputPsnrDb: psnr(inputMse), outputPsnrDb: psnr(outputMse) };
}

export async function createGpuProbe(canvas, { width, height, model }, onFailure) {
    if ((width * 4) % 256 || !model || model.weights.length !== 17 || model.weights.some(weight => !Number.isFinite(weight)) ||
        model.neighbours.length !== 8 || model.neighbours.some(pair => pair.length !== 2 ||
            pair.some(value => !Number.isInteger(value) || Math.abs(value) > 1))) {
        throw new Error("Компоновка синтетических кадров или веса не прошли проверку.");
    }
    const adapter = await navigator.gpu?.requestAdapter({ powerPreference: "high-performance" });
    if (!adapter) throw new Error("Браузер не предоставил адаптер WebGPU.");
    const timestamps = adapter.features.has("timestamp-query");
    const device = await adapter.requestDevice({ requiredFeatures: timestamps ? ["timestamp-query"] : [] });
    const context = canvas.getContext("webgpu");
    if (!context) { device.destroy(); throw new Error("Canvas WebGPU недоступен."); }
    const format = navigator.gpu.getPreferredCanvasFormat();
    const size = [width, height];
    const rgbaBytes = 4 * width * height;
    const resources = [];
    let allocatedBytes = 0;
    let disposed = false;
    const keep = (resource, bytes = 0) => { resources.push(resource); allocatedBytes += bytes; return resource; };
    const dispose = () => {
        if (disposed) return;
        disposed = true;
        context.unconfigure();
        for (const resource of resources) resource.destroy();
        device.destroy();
    };
    device.addEventListener("uncapturederror", event => {
        if (!disposed) onFailure(`Ошибка WebGPU: ${event.error.message}`);
    });
    void device.lost.then(info => { if (!disposed) onFailure(`Устройство WebGPU потеряно: ${info.message}`); });

    try {
        canvas.width = width;
        canvas.height = height;
        context.configure({ device, format, alphaMode: "opaque" });
        const input = keep(device.createTexture({ size, format: "rgba8unorm",
            usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC | GPUTextureUsage.TEXTURE_BINDING |
                GPUTextureUsage.RENDER_ATTACHMENT }), rgbaBytes);
        const output = keep(device.createTexture({ size, format: "rgba8unorm",
            usage: GPUTextureUsage.STORAGE_BINDING | GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_SRC }), rgbaBytes);
        const weights = Float32Array.from(model.weights);
        const parameters = keep(device.createBuffer({ size: weights.byteLength, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST }), weights.byteLength);
        device.queue.writeBuffer(parameters, 0, weights);
        const display = device.createShaderModule({ code: displayShader });
        const computePipeline = await device.createComputePipelineAsync({ layout: "auto",
            compute: { module: device.createShaderModule({ code: inferenceShader(model.neighbours) }), entryPoint: "infer" } });
        const renderPipeline = await device.createRenderPipelineAsync({ layout: "auto", vertex: { module: display, entryPoint: "vertex" },
            fragment: { module: display, entryPoint: "fragment", targets: [{ format }] } });
        const computeBindings = device.createBindGroup({ layout: computePipeline.getBindGroupLayout(0), entries: [
            { binding: 0, resource: input.createView() }, { binding: 1, resource: output.createView() },
            { binding: 2, resource: { buffer: parameters } }
        ] });
        const renderBindings = device.createBindGroup({ layout: renderPipeline.getBindGroupLayout(0),
            entries: [{ binding: 0, resource: output.createView() }] });
        const query = timestamps ? keep(device.createQuerySet({ type: "timestamp", count: 2 })) : null;
        const resolve = query ? keep(device.createBuffer({ size: 16, usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC }), 16) : null;
        const timing = query ? keep(device.createBuffer({ size: 16, usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST }), 16) : null;
        const results = [input, output].map(() => keep(device.createBuffer({ size: rgbaBytes,
            usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST }), rgbaBytes));

        async function render(frame, reference, takeGpuTime) {
            const start = performance.now();
            device.queue.copyExternalImageToTexture({ source: frame }, { texture: input, colorSpace: "srgb" }, size);
            const encoder = device.createCommandEncoder();
            const timed = query && takeGpuTime;
            const process = encoder.beginComputePass(timed ? { timestampWrites: { querySet: query,
                beginningOfPassWriteIndex: 0, endOfPassWriteIndex: 1 } } : {});
            process.setPipeline(computePipeline);
            process.setBindGroup(0, computeBindings);
            process.dispatchWorkgroups(Math.ceil(width / 8), Math.ceil(height / 8));
            process.end();
            const draw = encoder.beginRenderPass({ colorAttachments: [{ view: context.getCurrentTexture().createView(),
                loadOp: "clear", storeOp: "store", clearValue: [0, 0, 0, 1] }] });
            draw.setPipeline(renderPipeline);
            draw.setBindGroup(0, renderBindings);
            draw.draw(3);
            draw.end();
            if (timed) {
                encoder.resolveQuerySet(query, 0, 2, resolve, 0);
                encoder.copyBufferToBuffer(resolve, 0, timing, 0, 16);
            }
            if (reference) for (const [i, texture] of [input, output].entries()) {
                encoder.copyTextureToBuffer({ texture }, { buffer: results[i], bytesPerRow: width * 4 }, size);
            }
            device.queue.submit([encoder.finish()]);
            const cpuMs = performance.now() - start;
            await device.queue.onSubmittedWorkDone();
            const ready = performance.now();
            let computeGpuMs = null;
            if (timed) {
                await timing.mapAsync(GPUMapMode.READ);
                const stamps = new BigUint64Array(timing.getMappedRange());
                if (stamps[1] > stamps[0]) computeGpuMs = Number(stamps[1] - stamps[0]) / 1e6;
                timing.unmap();
            }
            let quality = null;
            if (reference) {
                await Promise.all(results.map(buffer => buffer.mapAsync(GPUMapMode.READ)));
                try { quality = evaluateQuality(...results.map(buffer => new Uint8Array(buffer.getMappedRange())), reference); }
                finally { for (const buffer of results) buffer.unmap(); }
            }
            return { cpuMs, ready, computeGpuMs, quality };
        }

        return { render, dispose, timestamps, allocatedBytes, adapterInfo: {
            vendor: adapter.info.vendor, architecture: adapter.info.architecture, isFallback: adapter.info.isFallbackAdapter ?? null
        } };
    } catch (error) {
        dispose();
        throw error;
    }
}
