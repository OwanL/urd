export const streamingFadeWidth = 4;
const initialRate = 58;
const maximumLagMs = 340;
const maximumBacklog = 72;

const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value));

// Positions are graphemes, independent of how the transport batches or the browser lays out text.
export class StreamingTextPace {
  private received = 0;
  private cursor = streamingFadeWidth;
  private rate = initialRate;
  private speed = initialRate;
  private lastArrival: number | null = null;
  private previousFrame = 0;
  private readonly arrivals: { end: number; at: number }[] = [];

  get remaining(): number {
    return this.received - this.cursor;
  }

  get pending(): boolean {
    return this.remaining > -streamingFadeWidth;
  }

  append(count: number, now: number) {
    if (!this.pending) this.previousFrame = now;
    if (this.lastArrival === null) {
      // Give the first letters some ink on the very first paint.
      this.cursor = 2.5;
    } else {
      const interval = now - this.lastArrival;
      if (interval > 0 && interval < 480) {
        const measuredRate = clamp((count * 1000) / interval, 24, 155);
        this.rate += (measuredRate - this.rate) * 0.32;
      }
    }
    this.received += count;
    this.lastArrival = now;
    this.cursor = Math.max(this.cursor, this.received - maximumBacklog + streamingFadeWidth);
    this.arrivals.push({ end: this.received, at: now });
    this.trimArrivals(now);
  }

  advance(now: number) {
    const elapsed = clamp(now - this.previousFrame, 0, 42);
    this.previousFrame = now;
    const bufferedDepth = Math.max(7, this.rate * 0.28);
    const targetSpeed = this.rate * clamp(0.48 + this.remaining / bufferedDepth, 0.42, 2.5);
    this.speed += (targetSpeed - this.speed) * (1 - Math.exp(-elapsed / 74));
    this.cursor = Math.min(
      this.received + streamingFadeWidth,
      this.cursor + (this.speed * elapsed) / 1000,
    );
    this.trimArrivals(now);
  }

  finish() {
    this.cursor = this.received + streamingFadeWidth;
    this.arrivals.length = 0;
  }

  private trimArrivals(now: number) {
    for (const { end, at } of this.arrivals) {
      if (now - at < maximumLagMs) break;
      this.cursor = Math.max(this.cursor, end + streamingFadeWidth);
    }
    while (this.arrivals[0] && this.arrivals[0].end + streamingFadeWidth <= this.cursor)
      this.arrivals.shift();
  }
}
