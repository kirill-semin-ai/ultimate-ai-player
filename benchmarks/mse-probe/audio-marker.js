class AudioMarkerProcessor extends AudioWorkletProcessor {
    quiet = 0;

    process(inputs, outputs) {
        const input = inputs[0][0];
        const output = outputs[0][0];
        if (!input || !output) return true;
        output.set(input);
        for (let i = 0; i < input.length; i++) {
            if (Math.abs(input[i]) > 0.06) {
                if (this.quiet > sampleRate * 0.25) this.port.postMessage((currentFrame + i) / sampleRate);
                this.quiet = 0;
            } else {
                this.quiet++;
            }
        }
        return true;
    }
}

registerProcessor("audio-marker", AudioMarkerProcessor);
