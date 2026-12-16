"use strict";

const width = 512;
const height = 288;
const fps = 24000 / 1001;
const frameCount = 192;
const markers = [24, 72, 120, 168];
const references = [38, 86, 134, 182];
const clamp = (value, limit) => Math.min(limit - 1, Math.max(0, value));

// Every pixel is generated here. Different shape families and phases are used for
// training and the held-out playback clip. No media or checkpoint is downloaded.
function referenceFrame(frame, training = false) {
    const full = Buffer.alloc(width * height);
    const x0 = (training ? 38 : 55) + frame * 1.1 % 140;
    const y0 = (training ? 88 : 63) + frame * 0.5 % 70;
    const patternX = Array.from({ length: width }, (_, x) => 16 * Math.sin(x / 8 + frame / 17));
    const patternY = Array.from({ length: height }, (_, y) => 13 * Math.cos(y / 11 - frame / 13));
    const pulse = !training && markers.some(mark => frame >= mark && frame < mark + 2);
    for (let y = 0; y < height; y++) {
        for (let x = 0; x < width; x++) {
            const dx = x - x0;
            const dy = y - y0;
            const shape = training ? Math.abs(dx) + Math.abs(dy) < 70 : dx * dx + dy * dy * 1.6 < 65 * 65;
            const texture = y > (training ? 190 : 175) && x > 200 && x < 488;
            let value = 96 + patternX[x] + patternY[y];
            if (shape) value += 88;
            if (texture) value += ((x + (training ? 2 * y : y) + frame) >> 2) % 2 ? 39 : -38;
            if (x >= 458 && y < 52) value = pulse ? 242 : 22;
            full[y * width + x] = Math.round(value);
        }
    }
    return full;
}

function degraded(full) {
    const blurred = Buffer.alloc(full.length);
    for (let y = 0; y < height; y++) {
        for (let x = 0; x < width; x++) {
            const i = y * width + x;
            const neighbours = full[y * width + clamp(x - 1, width)] + full[y * width + clamp(x + 1, width)] +
                full[clamp(y - 1, height) * width + x] + full[clamp(y + 1, height) * width + x];
            blurred[i] = Math.round((3 * full[i] + neighbours) / 7);
        }
    }
    return blurred;
}

function createFrames() {
    const video = Buffer.alloc(width * height * frameCount);
    const heldOut = [];
    for (let frame = 0; frame < frameCount; frame++) {
        const full = referenceFrame(frame);
        degraded(full).copy(video, frame * full.length);
        if (references.includes(frame)) heldOut.push(full);
    }
    return { video, heldOut: Buffer.concat(heldOut) };
}

const pulseExpression = markers.map(frame => {
    const from = (frame / fps).toFixed(7);
    const to = (frame / fps + 0.035).toFixed(7);
    return `gt(t\\,${from})*lt(t\\,${to})`;
}).join("+");
const audioFilter = `aevalsrc=0.16*sin(2*PI*1200*t)*(${pulseExpression}):s=48000:d=${frameCount / fps}`;

module.exports = { width, height, fps, frameCount, markers, references, referenceFrame, degraded, createFrames, audioFilter };
