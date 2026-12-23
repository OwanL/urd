import {
  maxBrowserRequestId,
  type BrowserAudioPacket,
  type BrowserAudioReply,
} from "./BrowserPage.ts";
import type { BrowserPageStream } from "./BrowserPageStream.ts";

export interface BrowserAudioState {
  enabled: boolean;
  status: "off" | "starting" | "playing" | "waiting" | "error";
  volume: number;
  error: string | null;
}

export const initialAudioState: BrowserAudioState = {
  enabled: false,
  status: "off",
  volume: 0.8,
  error: null,
};

const sampleRate = 24_000;
const scheduleLead = 0.05;
const maxScheduledAhead = 0.16;
const firstPacketTimeoutMs = 5000;
const packetTimeoutMs = 1500;

const muLawSamples = Float32Array.from({ length: 256 }, (_, byte) => {
  const x = byte - 128;
  return (Math.sign(x) * Math.expm1((Math.abs(x) * Math.log(256)) / 127)) / 255;
});

// One viewer's listening intent survives page changes and socket retries. Audio
// sources and the active request always belong to the currently selected page.
export class BrowserAudio {
  private readonly onChange: (state: BrowserAudioState) => void;
  private state = initialAudioState;
  private lastVolume = initialAudioState.volume;
  private signal: Pick<BrowserPageStream, "send"> | null = null;
  private connected = false;
  private requestId = 0;
  private activeRequestId: number | null = null;
  private context: AudioContext | null = null;
  private gain: GainNode | null = null;
  private readonly sources = new Set<AudioBufferSourceNode>();
  private nextPlaybackTime: number | null = null;
  private deadline: ReturnType<typeof setTimeout> | undefined;

  constructor(onChange: (state: BrowserAudioState) => void) {
    this.onChange = onChange;
  }

  attach(signal: Pick<BrowserPageStream, "send">): void {
    this.signal = signal;
  }

  detach(): void {
    this.stopRequest(true);
    this.connected = false;
    this.signal = null;
    if (this.state.enabled) this.update("waiting");
  }

  connectionOpened(): void {
    this.connected = true;
    if (this.state.enabled && this.activeRequestId === null) this.start();
  }

  connectionClosed(): void {
    this.connected = false;
    this.stopRequest(false);
    if (this.state.enabled) this.update("waiting");
  }

  toggle(): void {
    if (this.state.enabled) {
      this.stopRequest(true);
      this.releaseAudioContext();
      this.update("off");
      return;
    }

    if (this.state.volume === 0) this.state = { ...this.state, volume: this.lastVolume };
    try {
      this.resumeAudio();
    } catch {
      this.fail("Browser audio is unavailable.");
      return;
    }
    if (this.connected) this.start();
    else this.update("waiting");
  }

  setVolume(volume: number): void {
    if (!Number.isFinite(volume)) return;
    volume = Math.min(1, Math.max(0, volume));
    const audible = volume > 0;
    if (audible) this.lastVolume = volume;
    this.state = { ...this.state, volume };
    // A silent viewer shouldn't keep capturing audio. Start or stop on the input gesture.
    if (this.state.enabled !== audible) return this.toggle();
    if (this.gain) this.gain.gain.value = volume;
    this.onChange(this.state);
  }

  dispose(): void {
    this.stopRequest(true);
    this.signal = null;
    this.connected = false;
    this.releaseAudioContext();
    this.state = initialAudioState;
    this.lastVolume = initialAudioState.volume;
  }

  receive({ requestId }: BrowserAudioReply): void {
    if (requestId !== this.activeRequestId) return;
    this.fail("Browser audio is unavailable.");
  }

  receivePacket(packet: BrowserAudioPacket): void {
    if (
      packet.requestId !== this.activeRequestId ||
      this.context?.state !== "running" ||
      !this.gain
    )
      return;

    clearTimeout(this.deadline);
    this.deadline = setTimeout(() => this.fail("Browser audio timed out."), packetTimeoutMs);
    try {
      this.schedule(this.context, this.gain, packet.samples);
    } catch {
      this.fail("Could not play browser audio.");
      return;
    }
    if (this.state.status !== "playing") this.update("playing");
  }

  private resumeAudio(): void {
    if (typeof AudioContext === "undefined") throw new Error("AudioContext is unavailable.");
    if (!this.context || this.context.state === "closed") {
      this.context = new AudioContext();
      this.gain = this.context.createGain();
      this.gain.gain.value = this.state.volume;
      this.gain.connect(this.context.destination);
    }
    const context = this.context;
    void context.resume().catch(() => {
      if (this.context === context && this.state.enabled)
        this.fail("Could not start browser audio.");
    });
  }

  private start(): void {
    this.update("starting");
    const requestId = this.nextId();
    this.activeRequestId = requestId;
    if (!this.signal?.send({ type: "audio", requestId, enabled: true })) {
      this.activeRequestId = null;
      this.fail("Could not start browser audio.");
      return;
    }
    this.deadline = setTimeout(
      () => this.fail("Browser audio did not start."),
      firstPacketTimeoutMs,
    );
  }

  private schedule(context: AudioContext, gain: GainNode, samples: Uint8Array): void {
    const now = context.currentTime;
    // Refill after an underrun, or jump to fresh audio if a slow socket released a burst.
    if (
      this.nextPlaybackTime === null ||
      this.nextPlaybackTime < now ||
      this.nextPlaybackTime > now + maxScheduledAhead
    ) {
      this.stopSources();
      this.nextPlaybackTime = now + scheduleLead;
    }

    const buffer = context.createBuffer(1, samples.length, sampleRate);
    const output = buffer.getChannelData(0);
    for (let index = 0; index < output.length; index++)
      output[index] = muLawSamples[samples[index]!]!;
    const source = context.createBufferSource();
    source.buffer = buffer;
    source.connect(gain);
    source.onended = () => {
      this.sources.delete(source);
      source.disconnect();
    };
    source.start(this.nextPlaybackTime);
    this.sources.add(source);
    this.nextPlaybackTime += samples.length / sampleRate;
  }

  private stopRequest(sendDisable: boolean): void {
    clearTimeout(this.deadline);
    this.deadline = undefined;
    const hadRequest = this.activeRequestId !== null;
    this.activeRequestId = null;
    this.stopSources();
    this.nextPlaybackTime = null;
    if (sendDisable && hadRequest && this.connected)
      this.signal?.send({ type: "audio", requestId: this.nextId(), enabled: false });
  }

  private stopSources(): void {
    for (const source of this.sources) {
      source.onended = null;
      try {
        source.stop();
      } catch {
        // Already-ended scheduled sources need no further cleanup.
      }
      source.disconnect();
    }
    this.sources.clear();
  }

  private nextId(): number {
    this.requestId = (this.requestId % maxBrowserRequestId) + 1;
    return this.requestId;
  }

  private fail(message: string): void {
    this.stopRequest(true);
    this.releaseAudioContext();
    this.update("error", message);
  }

  private releaseAudioContext(): void {
    const context = this.context;
    this.context = null;
    this.gain = null;
    if (context && context.state !== "closed") void context.close().catch(() => undefined);
  }

  private update(status: BrowserAudioState["status"], error: string | null = null): void {
    const enabled = status !== "off" && status !== "error";
    this.state = { ...this.state, enabled, status, error };
    this.onChange(this.state);
  }
}
