// 40 ms of mono audio at 24 kHz. The viewer expands these μ-law values via a lookup table.
const blockLength = 960;
const muLawScale = 127 / Math.log(256);

class UrdAudioCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.samples = new Uint8Array(blockLength);
    this.count = 0;
    this.inFlight = false;
    this.port.onmessage = () => { this.inFlight = false; };
  }

  process(inputs, outputs) {
    const mono = inputs[0][0];
    // Leave the output at its default silence. A quiet tab still sends silent blocks.
    for (let i = 0; i < outputs[0][0].length; i++) {
      const value = Math.max(-1, Math.min(1, mono?.[i] || 0));
      this.samples[this.count++] = 128 + Math.round(Math.sign(value) * Math.log1p(255 * Math.abs(value)) * muLawScale);
      if (this.count < blockLength) continue;
      this.count = 0;
      // One unacknowledged block across both the message port and the Playwright bridge.
      // If the host stalls, discard this block instead of queuing stale audio.
      if (this.inFlight) continue;
      this.inFlight = true;
      this.port.postMessage(this.samples);
    }
    return true;
  }
}

registerProcessor("urd-audio-capture", UrdAudioCapture);
