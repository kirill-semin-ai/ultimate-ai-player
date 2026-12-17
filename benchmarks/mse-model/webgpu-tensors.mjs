export async function prepareTransforms(device, width, height) {
    const outWidth = width * 2;
    const outHeight = height * 2;
    const padWidth = Math.ceil(outWidth / 64) * 64;
    const padHeight = Math.ceil(outHeight / 64) * 64;
    const padLeft = Math.floor((padWidth - outWidth) / 4) * 2;
    const padTop = Math.floor((padHeight - outHeight) / 4) * 2;

    async function pipeline(code) {
        const module = device.createShaderModule({ code });
        const info = await module.getCompilationInfo();
        const errors = info.messages.filter(message => message.type === "error");
        if (errors.length) throw new Error(errors.map(error => error.message).join("\n"));
        return device.createComputePipelineAsync({ layout: "auto", compute: { module, entryPoint: "main" } });
    }

    function submit(algorithm, resources, fullWidth, fullHeight) {
        const bindings = device.createBindGroup({ layout: algorithm.getBindGroupLayout(0), entries: resources.map((resource, binding) => ({ binding, resource })) });
        const encoder = device.createCommandEncoder();
        const pass = encoder.beginComputePass();
        pass.setPipeline(algorithm);
        pass.setBindGroup(0, bindings);
        pass.dispatchWorkgroups(Math.ceil(fullWidth / 8), Math.ceil(fullHeight / 8));
        pass.end();
        device.queue.submit([encoder.finish()]);
    }

    const toSpan = await pipeline(`
        @group(0) @binding(0) var frames: texture_2d<f32>;
        @group(0) @binding(1) var<storage, read_write> input: array<f32>;
        @compute @workgroup_size(8, 8)
        fn main(@builtin(global_invocation_id) id: vec3<u32>) {
            if (id.x >= ${width}u || id.y >= ${height}u) { return; }
            let p = id.y * ${width}u + id.x;
            let color = textureLoad(frames, vec2<i32>(id.xy), 0);
            input[p] = color.r;
            input[p + ${width * height}u] = color.g;
            input[p + ${2 * width * height}u] = color.b;
        }`);
    const toRife = device.features.has("shader-f16") ? await pipeline(`
        enable f16;
        @group(0) @binding(0) var<storage, read> previous: array<f32>;
        @group(0) @binding(1) var<storage, read> following: array<f32>;
        @group(0) @binding(2) var<storage, read_write> input: array<f16>;
        @compute @workgroup_size(8, 8)
        fn main(@builtin(global_invocation_id) id: vec3<u32>) {
            if (id.x >= ${padWidth}u || id.y >= ${padHeight}u) { return; }
            let capacity = ${padWidth * padHeight}u;
            let p = id.y * ${padWidth}u + id.x;
            let x = i32(id.x) - ${padLeft};
            let y = i32(id.y) - ${padTop};
            for (var c = 0u; c < 3u; c++) {
                var a = 0.0;
                var b = 0.0;
                if (x >= 0 && x < ${outWidth} && y >= 0 && y < ${outHeight}) {
                    let pos = u32(y) * ${outWidth}u + u32(x) + c * ${outWidth * outHeight}u;
                    a = clamp(previous[pos], 0.0, 1.0);
                    b = clamp(following[pos], 0.0, 1.0);
                }
                input[p + c * capacity] = f16(a);
                input[p + (c + 3u) * capacity] = f16(b);
            }
            input[p + 6u * capacity] = 0.5h;
            input[p + 7u * capacity] = f16(f32(id.x) * (2.0 / ${padWidth - 1}.0) - 1.0);
            input[p + 8u * capacity] = f16(f32(id.y) * (2.0 / ${padHeight - 1}.0) - 1.0);
            input[p + 9u * capacity] = f16(2.0 / ${padWidth - 1}.0);
            input[p + 10u * capacity] = f16(2.0 / ${padHeight - 1}.0);
        }`) : null;

    function capture(video) {
        const texture = device.createTexture({ size: [width, height], format: "rgba8unorm",
            usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING });
        try {
            device.queue.copyExternalImageToTexture({ source: video }, { texture, colorSpace: "srgb" }, [width, height]);
            return texture;
        } catch (error) {
            texture.destroy();
            throw error;
        }
    }

    function spanInput(texture) {
        const buffer = device.createBuffer({ size: width * height * 12, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC });
        submit(toSpan, [texture.createView(), { buffer }], width, height);
        return buffer;
    }

    function rifeInput(previous, following) {
        if (!toRife) throw new Error("RIFE требует shader-f16 на фактическом WebGPU-устройстве.");
        const buffer = device.createBuffer({ size: padWidth * padHeight * 22, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC });
        submit(toRife, [{ buffer: previous }, { buffer: following }, { buffer }], padWidth, padHeight);
        return buffer;
    }

    async function readRgba(tensor) {
        const half = tensor.type === "float16";
        const line = half ? padWidth : outWidth;
        const planes = half ? padWidth * padHeight : outWidth * outHeight;
        const left = half ? padLeft : 0;
        const top = half ? padTop : 0;
        const preview = await pipeline(`
            ${half ? "enable f16;" : ""}
            @group(0) @binding(0) var<storage, read> rgb: array<${half ? "f16" : "f32"}>;
            @group(0) @binding(1) var<storage, read_write> pixels: array<u32>;
            @compute @workgroup_size(8, 8)
            fn main(@builtin(global_invocation_id) id: vec3<u32>) {
                if (id.x >= ${outWidth}u || id.y >= ${outHeight}u) { return; }
                let index = id.x + ${left}u + (id.y + ${top}u) * ${line}u;
                let color = vec4<f32>(f32(rgb[index]), f32(rgb[index + ${planes}u]), f32(rgb[index + ${planes * 2}u]), 1.0);
                pixels[id.x + id.y * ${outWidth}u] = pack4x8unorm(color);
            }`);
        const bytes = outWidth * outHeight * 4;
        const rendered = device.createBuffer({ size: bytes, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC });
        const staging = device.createBuffer({ size: bytes, usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ });
        try {
            submit(preview, [{ buffer: tensor.gpuBuffer }, { buffer: rendered }], outWidth, outHeight);
            const encoder = device.createCommandEncoder();
            encoder.copyBufferToBuffer(rendered, 0, staging, 0, bytes);
            device.queue.submit([encoder.finish()]);
            await staging.mapAsync(GPUMapMode.READ);
            return new Uint8ClampedArray(staging.getMappedRange().slice(0));
        } finally {
            staging.destroy();
            rendered.destroy();
        }
    }

    return { capture, spanInput, rifeInput, readRgba, outWidth, outHeight, padWidth, padHeight, padTop, padLeft };
}
