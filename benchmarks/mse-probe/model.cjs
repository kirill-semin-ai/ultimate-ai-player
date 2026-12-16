"use strict";

const { width, height, referenceFrame, degraded } = require("./fixture.cjs");

// A convolutional hidden layer with eight fixed, oriented 3x3 filters in both
// signs and ReLU. Fit the residual readout with ridge regression on paired pixels.
const neighbours = [[-1,-1], [0,-1], [1,-1], [-1,0], [1,0], [-1,1], [0,1], [1,1]];
const dimensions = 2 * neighbours.length + 1;

function featuresAt(input, x, y) {
    const center = input[y * width + x] / 255;
    const values = [1];
    for (const [dx, dy] of neighbours) {
        const px = Math.max(0, Math.min(width - 1, x + dx));
        const py = Math.max(0, Math.min(height - 1, y + dy));
        const delta = center - input[py * width + px] / 255;
        values.push(Math.max(0, delta), Math.max(0, -delta));
    }
    return values;
}

function solveRidge(matrix) {
    for (let col = 0; col < dimensions; col++) {
        const diagonal = matrix[col][col];
        for (let j = col; j <= dimensions; j++) matrix[col][j] /= diagonal;
        for (let row = 0; row < dimensions; row++) {
            if (row === col) continue;
            const scale = matrix[row][col];
            for (let j = col; j <= dimensions; j++) matrix[row][j] -= scale * matrix[col][j];
        }
    }
    return matrix.map(row => Math.fround(row[dimensions]));
}

function trainModel() {
    const gram = Array.from({ length: dimensions }, () => new Float64Array(dimensions + 1));
    for (const frame of [3, 17, 26, 42, 59, 71]) {
        const full = referenceFrame(frame, true);
        const input = degraded(full);
        for (let y = 2; y < height - 2; y += 3) {
            for (let x = 2; x < width - 2; x += 3) {
                const values = featuresAt(input, x, y);
                const i = y * width + x;
                const residual = (full[i] - input[i]) / 255;
                for (let row = 0; row < dimensions; row++) {
                    for (let col = 0; col < dimensions; col++) gram[row][col] += values[row] * values[col];
                    gram[row][dimensions] += values[row] * residual;
                }
            }
        }
    }
    for (let i = 0; i < dimensions; i++) gram[i][i] += 0.35;
    return solveRidge(gram);
}

function infer(input, weights, x, y) {
    const values = featuresAt(input, x, y);
    const residual = values.reduce((sum, value, i) => sum + value * weights[i], 0);
    return Math.max(0, Math.min(255, Math.round(input[y * width + x] + 255 * residual)));
}

module.exports = { trainModel, infer, neighbours };
