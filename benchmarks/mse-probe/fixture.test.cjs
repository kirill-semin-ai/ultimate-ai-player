"use strict";

const assert = require("node:assert/strict");
const { test } = require("node:test");
const { width, height, fps, frameCount, markers, references, referenceFrame, degraded } = require("./fixture.cjs");
const { trainModel, infer } = require("./model.cjs");

test("the media recipe has ordered synchronized markers and separate held-out rasters", () => {
    assert.equal(width * 4 % 256, 0);
    assert.equal(frameCount / fps, 8.008);
    assert.deepEqual(markers.map(frame => Math.round(frame / fps * 1000)), [1001, 3003, 5005, 7007]);
    assert.ok(references.every(frame => frame < frameCount && !markers.some(mark => Math.abs(frame - mark) < 3)));
    assert.notDeepEqual(referenceFrame(references[0], true), referenceFrame(references[0]));
    assert.deepEqual(referenceFrame(references[0]), referenceFrame(references[0]));
    for (const mark of markers) {
        const pixel = 25 * width + 480;
        assert.ok(referenceFrame(mark - 1)[pixel] < 30);
        assert.ok(referenceFrame(mark)[pixel] > 220);
        assert.ok(referenceFrame(mark + 1)[pixel] > 220);
    }
});

test("supervised convolution is deterministic and restores the held-out synthetic frames", () => {
    const weights = trainModel();
    assert.equal(weights.length, 17);
    assert.ok(weights.every(Number.isFinite));
    assert.deepEqual(weights, trainModel());
    for (const frame of references) {
        const original = referenceFrame(frame);
        const input = degraded(original);
        let inputError = 0;
        let outputError = 0;
        for (let y = 0; y < height; y++) {
            for (let x = 0; x < width; x++) {
                const i = y * width + x;
                inputError += (input[i] - original[i]) ** 2;
                outputError += (infer(input, weights, x, y) - original[i]) ** 2;
            }
        }
        assert.ok(10 * Math.log10(inputError / outputError) > 1, `No PSNR gain in controlled raster ${frame}`);
    }
});
