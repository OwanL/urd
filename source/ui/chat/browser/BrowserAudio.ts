import { maxBrowserRequestId, type BrowserAudioReply } from "./BrowserPage.ts";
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

// One viewer's listening intent survives tab changes and socket retries. The peer,
// pending answer and media track belong to exactly one connection to one page.
export class BrowserAudio {
  private readonly onChange: (state: BrowserAudioState) => void;
  private state = initialAudioState;
  private signal: Pick<BrowserPageStream, "send"> | null = null;
  private connected = false;
  private output: HTMLAudioElement | null = null;
  private peer: RTCPeerConnection | null = null;
  private requestId = 0;
  private pending: number | null = null;
  private deadline: ReturnType<typeof setTimeout> | undefined;

  constructor(onChange: (state: BrowserAudioState) => void) {
    this.onChange = onChange;
  }

  attach(signal: Pick<BrowserPageStream, "send">): void {
    this.signal = signal;
  }

  detach(): void {
    this.closePeer();
    this.connected = false;
    this.signal = null;
    if (this.state.enabled) this.update("waiting");
  }

  connectionOpened(): void {
    this.connected = true;
    if (this.state.enabled && !this.peer) this.start();
  }

  connectionClosed(): void {
    this.connected = false;
    if (!this.state.enabled) return;
    this.closePeer();
    this.update("waiting");
  }

  toggle(): void {
    if (this.state.enabled) {
      this.closePeer();
      this.update("off");
      return;
    }
    try {
      // Prime the same element in the user gesture, before asynchronous signaling.
      this.output ??= new Audio();
      this.output.volume = this.state.volume;
      this.output.srcObject = new MediaStream();
      void this.output.play().catch(() => {});
      if (this.connected) this.start();
      else this.update("waiting");
    } catch {
      this.fail("Browser audio is unavailable.");
    }
  }

  setVolume(volume: number): void {
    if (!Number.isFinite(volume)) return;
    volume = Math.min(1, Math.max(0, volume));
    if (this.output) this.output.volume = volume;
    this.state = { ...this.state, volume };
    this.onChange(this.state);
  }

  dispose(): void {
    this.closePeer();
    this.output = null;
    this.signal = null;
    this.state = initialAudioState;
  }

  private start(): void {
    this.update("starting");
    try {
      const peer = new RTCPeerConnection({ iceServers: [] });
      this.peer = peer;
      this.deadline = setTimeout(() => this.fail("Browser audio did not connect."), 15000);
      peer.addTransceiver("audio", { direction: "recvonly" });
      // A media element can start before ICE has found a working network path.
      let playbackStarted = false;
      const confirmPlayback = () => {
        if (!playbackStarted || peer.connectionState !== "connected") return;
        clearTimeout(this.deadline);
        this.update("playing");
      };
      peer.ontrack = ({ track }) => {
        if (peer !== this.peer || !this.output) return;
        this.output.srcObject = new MediaStream([track]);
        void this.output.play().then(
          () => {
            if (peer !== this.peer) return;
            playbackStarted = true;
            confirmPlayback();
          },
          () => {
            if (peer === this.peer) this.fail("Playback was blocked. Select audio to retry.");
          },
        );
      };
      peer.onconnectionstatechange = () => {
        if (peer !== this.peer) return;
        if (peer.connectionState === "failed") this.fail("Browser audio connection failed.");
        if (peer.connectionState === "disconnected" && this.state.status === "playing") {
          this.update("waiting");
          this.deadline = setTimeout(() => this.fail("Browser audio connection lost."), 5000);
        } else if (peer.connectionState === "connected") confirmPlayback();
      };
      // Non-trickle ICE: send one offer with all local candidates, never a partial SDP.
      peer.onicegatheringstatechange = () => {
        if (peer !== this.peer || peer.iceGatheringState !== "complete") return;
        peer.onicegatheringstatechange = null;
        const offer = peer.localDescription?.sdp;
        this.pending = this.nextId();
        if (!offer || !this.signal?.send({ type: "audio", requestId: this.pending, offer }))
          this.fail("Could not send browser audio request.");
      };
      void peer.setLocalDescription().catch(() => {
        if (peer === this.peer) this.fail("Could not start browser audio.");
      });
    } catch {
      this.fail("Browser audio is unavailable.");
    }
  }

  receive({ requestId, answer }: BrowserAudioReply): void {
    const peer = this.peer;
    if (!peer || requestId !== this.pending) return;
    this.pending = null;
    if (!answer) return this.fail("Browser audio is unavailable.");
    void peer.setRemoteDescription({ type: "answer", sdp: answer }).catch(() => {
      if (peer === this.peer) this.fail("Could not start browser audio.");
    });
  }

  private nextId(): number {
    this.requestId = (this.requestId % maxBrowserRequestId) + 1;
    return this.requestId;
  }

  private closePeer(): void {
    clearTimeout(this.deadline);
    this.pending = null;
    if (this.peer && this.connected)
      this.signal?.send({ type: "audio", requestId: this.nextId(), offer: null });
    this.peer?.close();
    this.peer = null;
    this.output?.pause();
    if (this.output) this.output.srcObject = null;
  }

  private fail(message: string): void {
    this.closePeer();
    this.update("error", message);
  }

  private update(status: BrowserAudioState["status"], error: string | null = null): void {
    const enabled = status !== "off" && status !== "error";
    this.state = { ...this.state, enabled, status, error };
    this.onChange(this.state);
  }
}
