// Record the Web Audio boundary without a sound device or a real playback clock.
export class FakeAudioContext {
  static readonly created: FakeAudioContext[] = [];
  currentTime = 0;
  state = "suspended";
  destination = {};
  resumeCalls = 0;
  gain = { value: 1 };
  buffers: Float32Array[] = [];
  sampleRates: number[] = [];
  starts: number[] = [];
  stops = 0;

  constructor() {
    FakeAudioContext.created.push(this);
  }

  createGain() {
    return { gain: this.gain, connect: () => {} };
  }

  createBuffer(_channels: number, length: number, sampleRate: number) {
    const samples = new Float32Array(length);
    this.buffers.push(samples);
    this.sampleRates.push(sampleRate);
    return { getChannelData: () => samples };
  }

  createBufferSource() {
    return {
      connect: () => {},
      disconnect: () => {},
      start: (time: number) => this.starts.push(time),
      stop: () => this.stops++,
    };
  }

  resume() {
    this.state = "running";
    this.resumeCalls++;
    return Promise.resolve();
  }

  close() {
    this.state = "closed";
    return Promise.resolve();
  }
}
