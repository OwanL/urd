import {
  maxBrowserRequestId,
  type BrowserAudioPacket,
  type BrowserPageCommand,
  type BrowserPageControlReply,
} from "./BrowserPage.ts";

export type BrowserPageStreamState = "connecting" | "open" | "closed";

export interface BrowserPageStreamHandlers {
  frame(frame: Blob): void;
  audio(packet: BrowserAudioPacket): void;
  control(reply: BrowserPageControlReply): void;
  stateChange(state: BrowserPageStreamState, failure: string | null): void;
}

// The host seeds a newly connected stream with its first frame; an open
// connection that stays silent gets a bounded number of retries.
const firstFrameTimeoutMs = 3000;
const firstFrameRetryLimit = 2;

// A slow socket may drop intermediate drag samples, but never its boundaries.
const moveBufferLimit = 16 * 1024;
const audioMarker = 0x41; // 'A', then a little-endian request ID and 40 ms of mono μ-law samples.
const audioHeaderSize = 5;
const audioPacketSize = audioHeaderSize + 960;

function readControlReply(data: string): BrowserPageControlReply | null {
  try {
    const reply = JSON.parse(data) as {
      type?: unknown;
      requestId?: unknown;
      text?: unknown;
      error?: unknown;
    } | null;
    if (
      typeof reply?.requestId !== "number" ||
      !Number.isInteger(reply.requestId) ||
      reply.requestId <= 0
    )
      return null;
    if (
      reply.type === "copy" &&
      reply.requestId <= maxBrowserRequestId &&
      (typeof reply.text === "string" || reply.text === null)
    )
      return { type: "copy", requestId: reply.requestId, text: reply.text };
    if (reply.type === "audio" && reply.requestId <= maxBrowserRequestId && reply.error === true)
      return { type: "audio", requestId: reply.requestId, error: true };
  } catch {
    // Ignore malformed and unknown control messages without disrupting frames.
  }
  return null;
}

// One page's live JPEG stream on the session's host; reconnects with backoff
// until its owner closes it.
export class BrowserPageStream {
  private readonly sessionId: string;
  private readonly pageId: string;
  private readonly handlers: BrowserPageStreamHandlers;
  private socket: WebSocket | null = null;
  private retryTimer: ReturnType<typeof setTimeout> | undefined;
  private firstFrameTimer: ReturnType<typeof setTimeout> | undefined;
  private failures = 0;
  private silentOpens = 0;
  private framesSinceOpen = 0;
  private closed = false;

  constructor(sessionId: string, pageId: string, handlers: BrowserPageStreamHandlers) {
    this.sessionId = sessionId;
    this.pageId = pageId;
    this.handlers = handlers;
  }

  open(): void {
    if (this.closed || this.socket) return;
    this.connect();
  }

  close(): void {
    this.closed = true;
    clearTimeout(this.retryTimer);
    this.retryTimer = undefined;
    this.clearFirstFrameTimer();
    this.socket?.close();
    this.socket = null;
  }

  send(command: BrowserPageCommand): boolean {
    const socket = this.socket;
    if (!socket || socket.readyState !== WebSocket.OPEN) return false;
    if (
      command.type === "pointer" &&
      command.phase === "move" &&
      socket.bufferedAmount >= moveBufferLimit
    )
      return false;
    socket.send(JSON.stringify(command));
    return true;
  }

  private connect(): void {
    const socket = new WebSocket(
      `ws${location.protocol === "https:" ? "s" : ""}://${location.host}/browser-view/` +
        `${encodeURIComponent(this.sessionId)}/${encodeURIComponent(this.pageId)}`,
    );
    socket.binaryType = "arraybuffer";
    this.socket = socket;
    this.framesSinceOpen = 0;
    this.handlers.stateChange("connecting", null);
    socket.onopen = () => {
      if (socket !== this.socket) return;
      this.failures = 0;
      this.watchForFirstFrame();
      this.handlers.stateChange("open", null);
    };
    socket.onmessage = (event) => {
      if (socket !== this.socket) return;
      if (typeof event.data === "string") {
        const reply = readControlReply(event.data);
        if (reply) this.handlers.control(reply);
        return;
      }
      if (!(event.data instanceof ArrayBuffer)) return;
      const packet = new Uint8Array(event.data);
      if (packet[0] === audioMarker) {
        if (packet.byteLength !== audioPacketSize) return;
        const requestId = new DataView(event.data).getInt32(1, true);
        if (requestId > 0)
          this.handlers.audio({ requestId, samples: packet.subarray(audioHeaderSize) });
        return;
      }
      if (packet[0] !== 0xff || packet[1] !== 0xd8) return;
      this.framesSinceOpen += 1;
      this.silentOpens = 0;
      this.clearFirstFrameTimer();
      this.handlers.frame(new Blob([event.data], { type: "image/jpeg" }));
    };
    socket.onclose = (event) => {
      if (socket !== this.socket) return;
      this.socket = null;
      this.clearFirstFrameTimer();
      if (this.closed) return;
      this.failures += 1;
      this.handlers.stateChange("closed", event.reason || "Connection lost.");
      const delay = Math.min(500 * 2 ** (this.failures - 1), 5000);
      this.retryTimer = setTimeout(() => {
        this.retryTimer = undefined;
        this.connect();
      }, delay);
    };
  }

  // A seeded stream should show its first frame quickly; an open connection
  // that stays silent is dropped so the usual backoff can reconnect it.
  private watchForFirstFrame(): void {
    if (this.silentOpens >= firstFrameRetryLimit) return;
    this.firstFrameTimer = setTimeout(() => {
      this.firstFrameTimer = undefined;
      if (this.framesSinceOpen > 0) return;
      this.silentOpens += 1;
      this.socket?.close();
    }, firstFrameTimeoutMs);
  }

  private clearFirstFrameTimer(): void {
    clearTimeout(this.firstFrameTimer);
    this.firstFrameTimer = undefined;
  }
}
